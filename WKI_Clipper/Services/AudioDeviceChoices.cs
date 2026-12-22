using System;
using System.Collections.Generic;
using System.Linq;

namespace WKI_Clipper.Services;

/// <param name="Selected">Index into <paramref name="Items"/>; -1 when the list is empty.</param>
/// <param name="MissingId">The saved value when its device is not there (its entry is in the list), else null.</param>
internal sealed record AudioDeviceChoiceList(IReadOnlyList<AudioDeviceInfo> Items, int Selected, string? MissingId);

/// <summary>The device picker of the Audio tab.</summary>
internal static class AudioDeviceChoices
{
    /// <summary>The saved device by id or name, as the recording looks it up; null = the recording takes the Windows default.</summary>
    internal static AudioDeviceInfo? Saved(IReadOnlyList<AudioDeviceInfo> devices, string? saved)
        => devices.FirstOrDefault(d => d.Id == saved || d.Name == saved);

    /// <summary>
    /// A saved device that is not connected gets its own entry: the recording then uses the Windows default, so showing
    /// the first device of the list would name the wrong one. Its id stays the saved value, so nothing is rewritten.
    /// </summary>
    internal static AudioDeviceChoiceList Build(IReadOnlyList<AudioDeviceInfo> devices, AudioDeviceKind kind, string? saved)
    {
        var items = devices.ToList();
        int fallback = items.Count > 0 ? 0 : -1;
        if (string.IsNullOrWhiteSpace(saved) || saved == "default") return new(items, fallback, null);

        int found = items.FindIndex(d => d.Id == saved || d.Name == saved);
        if (found >= 0) return new(items, found, null);

        // Older files may hold the endpoint id, which means nothing to a reader.
        string name = saved.StartsWith("{0.", StringComparison.Ordinal) ? L.T("Gespeichertes Gerät", "Saved device") : saved;
        items.Add(new AudioDeviceInfo(saved, name + L.T(" (nicht verbunden, Windows-Standard wird genutzt)",
                                                        " (not connected, Windows default is used)"), kind));
        return new(items, items.Count - 1, saved);
    }
}
