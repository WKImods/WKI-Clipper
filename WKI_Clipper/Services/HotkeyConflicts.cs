using System.Collections.Generic;
using System.Linq;
using System.Text;
using WKI_Clipper.Models;
using WKI_Clipper.ViewModels;

namespace WKI_Clipper.Services;

/// <summary>A hotkey Windows refused because the combination is taken.</summary>
public readonly record struct HotkeyConflict(string Action, HotkeyModifier Modifiers, uint Key);

/// <summary>When and how the user hears about hotkeys that are taken.</summary>
internal static class HotkeyConflicts
{
    /// <summary>
    /// A recorder takes all hotkeys off and puts them back; what was taken before is still taken then, and saying so after every
    /// recording would only annoy. After a change of the settings it is said again: the user may just have chosen the taken key.
    /// </summary>
    public static bool IsNews(IReadOnlyCollection<HotkeyConflict> before, IReadOnlyCollection<HotkeyConflict> now, bool settingsChanged)
        => now.Count > 0 && (settingsChanged || now.Any(c => !before.Contains(c)));

    public static string Describe(AppSettings settings, IEnumerable<HotkeyConflict> conflicts)
    {
        var text = new StringBuilder(L.T("Schon belegt und deshalb ohne Wirkung:", "Already taken, so they do nothing:"));
        foreach (var c in conflicts)
        {
            var keys = HotkeyEntryViewModel.Describe(new HotkeyBinding { Modifiers = c.Modifiers, Key = c.Key });
            text.Append('\n').Append(keys).Append(": ").Append(HotkeyNames.Of(c.Action) ?? HotkeyService.DescribeAction(settings, c.Action));
        }
        return text.ToString();
    }
}
