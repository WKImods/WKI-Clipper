using System.Text;
using WKI_Clipper.Models;
using WKI_Clipper.Services.AutoClicker;

namespace WKI_Clipper.ViewModels;

/// <summary>
/// Static utility for rendering hotkey bindings as human-friendly strings.
/// (Was a full ViewModel earlier — collapsed to a util after the MVVM-based
/// hotkey rebinding UI proved fragile and was replaced with procedural code-behind
/// in HotkeysView.xaml.cs.)
/// </summary>
public static class HotkeyEntryViewModel
{
    public static string Describe(HotkeyBinding b)
    {
        if (b.Key == 0) return "—";

        var sb = new StringBuilder();
        if ((b.Modifiers & HotkeyModifier.Control) != 0) sb.Append(Services.L.T("Strg + ", "Ctrl + "));
        if ((b.Modifiers & HotkeyModifier.Alt) != 0)     sb.Append("Alt + ");
        if ((b.Modifiers & HotkeyModifier.Shift) != 0)   sb.Append("Shift + ");
        if ((b.Modifiers & HotkeyModifier.Win) != 0)     sb.Append("Win + ");
        sb.Append(KeyName(b.Key));
        return sb.ToString();
    }

    private static string KeyName(uint vk) => vk switch
    {
        // Shorter here than in the AutoClicker tab.
        0x0D => "Enter",
        0x08 => "Backspace",
        0x25 => "←",
        0x26 => "↑",
        0x27 => "→",
        0x28 => "↓",
        _ when HasSharedName(vk) => ClickerHotkey.KeyName((int)vk),
        _ => $"VK_0x{vk:X}"
    };

    /// <summary>The keys that are named by the AutoClicker's list, so both tabs call them the same; rare ones keep showing their code.</summary>
    private static bool HasSharedName(uint vk) => vk
        is 0x09 or 0x13 or 0x91                      // Tab, Pause, scroll lock
        or >= 0x20 and <= 0x24                       // space, page up/down, end, home
        or >= 0x2C and <= 0x2E                       // print screen, insert, delete
        or >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A
        or >= 0x60 and <= 0x6B or >= 0x6D and <= 0x87 // numpad, F1..F24
        || ClickerHotkey.IsCharacterKey((int)vk);
}
