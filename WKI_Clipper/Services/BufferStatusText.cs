using System;

namespace WKI_Clipper.Services;

/// <summary>The words for a <see cref="BufferStatus"/>: how long the lookback is and, if less than set, why.</summary>
internal static class BufferStatusText
{
    /// <summary>The lookback of a running buffer.</summary>
    public static string Lookback(BufferStatus s, int segmentSeconds)
    {
        string filled = DurationText.FormatActual(s.FilledSeconds);
        string configured = DurationText.Format(s.ConfiguredSeconds);
        if (s.Shortened)
        {
            string possible = DurationText.Format(s.PossibleSeconds);
            return L.T($"Rückblick {filled}, höchstens {possible} statt {configured}: {Why(s)}",
                       $"Lookback {filled}, at most {possible} instead of {configured}: {Why(s)}");
        }
        // Only closed segments count, so a full ring reads up to one segment short.
        return s.FilledSeconds >= s.PossibleSeconds - Math.Max(2, segmentSeconds)
            ? L.T($"Rückblick {configured}", $"Lookback {configured}")
            : L.T($"Rückblick {filled} von {configured}, füllt sich noch", $"Lookback {filled} of {configured}, still filling");
    }

    /// <summary>Why the buffer is not running because not even the shortest length fits; null when it is just off.</summary>
    public static string? Stopped(BufferStatus s)
    {
        if (s.Running || s.PossibleSeconds > 0) return null;
        string size = DiskPlan.FormatBytes(s.LimitBytes);
        return s.Reason switch
        {
            LookbackLimit.DriveFull => L.T($"auf {s.Drive} ist zu wenig Platz. Platz schaffen und neu starten",
                                           $"not enough space on {s.Drive}. Free some space and start again"),
            LookbackLimit.DiskLimit => L.T($"„Festplatten-Cache maximal“ ({size}) ist zu klein. Wert unter Video erhöhen",
                                           $"“Maximum disk cache” ({size}) is too small. Raise it under Video"),
            _ => Why(s)
        };
    }

    /// <summary>The settings page's warning for a length the disk cannot hold; null when it fits.</summary>
    public static string? ForecastWarning(DiskForecast f)
    {
        if (f.Limit is not { } limit) return null;
        string size = DiskPlan.FormatBytes(limit.Bytes);
        string effective = DurationText.Format(f.Decision.EffectiveSeconds);
        if (limit.Reason == LookbackLimit.DiskLimit)
            return f.Decision.CannotStart
                ? L.T($"„Festplatten-Cache maximal“ ({size}) ist zu klein, der Buffer kann nicht starten. Den Wert erhöhen.",
                      $"“Maximum disk cache” ({size}) is too small, the buffer cannot start. Raise the value.")
                : L.T($"„Festplatten-Cache maximal“ ({size}) begrenzt den Rückblick auf {effective}. Für die volle Länge den Wert erhöhen.",
                      $"“Maximum disk cache” ({size}) limits the lookback to {effective}. Raise it for the full length.");

        string head = L.T($"Auf {limit.Drive} ist zu wenig Platz (frei: {size}, „Freien Platz reservieren“ bleibt frei).",
                          $"Not enough space on {limit.Drive} (free: {size}, “Keep disk space free” stays free).");
        string consequence = f.Decision.CannotStart
            ? L.T("Der Buffer kann nicht starten.", "The buffer cannot start.")
            : L.T($"Der Rückblick ist auf {effective} begrenzt.", $"The lookback is limited to {effective}.");
        return head + " " + consequence + " " + L.T("Platz schaffen oder unter Einstellungen → Pfade einen anderen Buffer-Ordner wählen.",
                                                   "Free some space or choose another buffer folder under Settings → Paths.");
    }

    /// <summary>The settings page's warning for a memory ring shorter than the chosen length; null when it fits.</summary>
    public static string? MemoryWarning(StorageDecision d)
    {
        if (!d.Shortened) return null;
        string length = DurationText.Format(d.LookbackSeconds);
        // Only "Automatic" gets here, and it left the disk for lack of space: the advice below would lead back to both.
        if (d.Reason == StorageReason.DiskTooSmall)
            return L.T($"Auf dem Pufferlaufwerk ist zu wenig Platz, deshalb nutzt der Buffer den Arbeitsspeicher und hält {length}. Für die volle Länge „Festplatten-Cache maximal“ erhöhen oder Platz schaffen und den Buffer aus- und wieder einschalten.",
                       $"The buffer drive has too little space, so the buffer uses the RAM and keeps {length}. For the full length, raise “Maximum disk cache”, or free some space and turn the buffer off and on again.");
        // MemoryChosen on a shortened ring = the budget of the settings; LowMemory = the free RAM.
        string head = d.Reason == StorageReason.MemoryChosen
            ? L.T($"Das Arbeitsspeicher-Limit ({DiskPlan.FormatBytes(d.BudgetBytes)}) begrenzt den Rückblick auf {length}.",
                  $"The memory limit ({DiskPlan.FormatBytes(d.BudgetBytes)}) limits the lookback to {length}.")
            : L.T($"Zu wenig Arbeitsspeicher — der Buffer läuft nur mit {length}.",
                  $"Not enough RAM — the buffer only runs with {length}.");
        return head + " " + L.T("Für längere Rückblicke „Automatisch“ oder „Nur Festplatte“ wählen.",
                                "For longer lookbacks choose “Automatic” or “Disk only”.");
    }

    private static string Why(BufferStatus s)
    {
        string size = DiskPlan.FormatBytes(s.LimitBytes);
        return s.Reason switch
        {
            LookbackLimit.LowRam => L.T("wenig Arbeitsspeicher frei, wird von selbst wieder länger",
                                        "little free memory, it grows again on its own"),
            LookbackLimit.DriveFull => L.T($"auf {s.Drive} ist zu wenig Platz, wird wieder länger, sobald Platz frei ist",
                                           $"not enough space on {s.Drive}, it grows again once space is free"),
            LookbackLimit.DiskLimit => L.T($"durch „Festplatten-Cache maximal“ ({size}), für die volle Länge den Wert unter Video erhöhen",
                                           $"limited by “Maximum disk cache” ({size}), raise it under Video for the full length"),
            // The RAM limit has no control in the UI, and no storage choice is named: "Automatic" gets here too, when the disk is full.
            LookbackLimit.RamLimit => L.T($"durch das Arbeitsspeicher-Limit ({size}), für die volle Länge braucht der Buffer die Festplatte (Einstellungen unter Video)",
                                          $"limited by the memory limit ({size}), the full length needs the disk (see the settings under Video)"),
            _ => ""
        };
    }
}
