using System.Globalization;
using WKI_Clipper.Models;

namespace WKI_Clipper.Services;

/// <summary>The manual bitrate field and the bitrate hint of the video page.</summary>
internal static class BitrateInput
{
    /// <summary>
    /// A typed value in bps, held to the same limits a loaded file is: the field used to take "25" (meant as Mbps) and
    /// record with it until the next start. False = not a number.
    /// </summary>
    internal static bool TryParse(string? text, out int bps, out bool clamped)
    {
        bps = 0;
        clamped = false;
        var digits = (text ?? "").Replace("_", "").Replace(" ", "");
        if (!long.TryParse(digits, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long value)) return false;
        bps = (int)System.Math.Clamp(value, SettingsNormalization.MinVideoBitrate, SettingsNormalization.MaxVideoBitrate);
        clamped = bps != value;
        return true;
    }

    /// <summary>What the recording will really use; "Native" scales with the monitor being captured.</summary>
    internal static string Hint(AppSettings settings, CaptureSource? source, bool clamped)
    {
        var v = settings.Video;
        int mbps = FFmpegCommandBuilder.EffectiveBitrate(settings, source) / 1_000_000;
        if (v.Quality == QualityPreset.Custom)
        {
            string manual = L.T($"Manuell: {mbps} Mbps", $"Manual: {mbps} Mbps");
            if (!clamped) return manual;
            const int min = SettingsNormalization.MinVideoBitrate, max = SettingsNormalization.MaxVideoBitrate;
            return manual + L.T($" (angepasst, erlaubt sind {min} bis {max} bps)", $" (adjusted, allowed: {min} to {max} bps)");
        }

        return v.Resolution == ResolutionPreset.Native
            ? L.T($"Effektive Bitrate: {mbps} Mbps (errechnet aus Qualität × Monitorgröße)",
                  $"Effective bitrate: {mbps} Mbps (derived from quality × monitor size)")
            : L.T($"Effektive Bitrate: {mbps} Mbps (errechnet aus Qualität × Auflösung)",
                  $"Effective bitrate: {mbps} Mbps (derived from quality × resolution)");
    }
}
