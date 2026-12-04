using System;
using WKI_Clipper.Models;

namespace WKI_Clipper.Services;

public static class ClipActions
{
    public static bool IsAction(string action) => action is HotkeyActions.SaveReplayShort
        or HotkeyActions.SaveReplayMedium or HotkeyActions.SaveReplayLong;

    public static int RequestedSeconds(AppSettings settings, string action)
        => settings.ReplayBuffer.ClipActionSeconds.TryGetValue(action, out int seconds)
            ? Math.Clamp(seconds, 15, 1800) : 60;

    public static int ClampToCapacity(int requested, int available)
        => Math.Min(Math.Max(0, requested), Math.Max(0, available));

    public static string BindingHint(AppSettings settings, string action)
        => settings.Hotkeys.TryGetValue(action, out var binding) && binding.Key != 0
            ? HotkeyService.DescribeBinding(binding) : L.T("unbelegt", "unbound");
}
