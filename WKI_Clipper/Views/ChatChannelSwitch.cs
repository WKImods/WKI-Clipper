using System;

namespace WKI_Clipper.Views;

/// <summary>The chat widget saves a channel name without connecting to it; these say when the two differ.</summary>
internal static class ChatChannelSwitch
{
    internal static bool IsOtherChannel(string running, string saved)
        => !string.Equals(running, saved.Trim().TrimStart('#'), StringComparison.OrdinalIgnoreCase);

    /// <summary>The chat is on, but on another channel than the saved one: Enter switches.</summary>
    internal static bool IsPending(bool enabled, string running, string saved)
        => enabled && saved.Length > 0 && IsOtherChannel(running, saved);
}
