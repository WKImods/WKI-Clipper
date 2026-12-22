using System;
using System.Collections.Generic;
using System.Linq;

namespace WKI_Clipper.Services;

/// <summary>What one completed buffer segment holds: how many pictures in what time.</summary>
internal readonly record struct SegmentPictures(DateTime EndUtc, TimeSpan Duration, int Pictures);

/// <summary>
/// Notices a run whose capture or encoder does not keep up: segments complete on time, so nothing else in the app sees that
/// they hold only a part of the pictures. One instance per run, and it reports at most once.
/// </summary>
internal sealed class FrameRateWatch
{
    /// <summary>Below this share of the set frame rate a segment counts as slow.</summary>
    public const double MinShare = 0.7;
    /// <summary>One slow segment is a loading screen; this many in a row are a problem.</summary>
    public const int SegmentsInARow = 3;
    /// <summary>A run starts while a game loads or switches its mode: segments that began this early do not count.</summary>
    public static readonly TimeSpan WarmUp = TimeSpan.FromSeconds(30);

    private readonly DateTime _startedUtc;
    private bool _reported;

    public FrameRateWatch(int fps, DateTime startedUtc)
    {
        Fps = Math.Max(1, fps);
        _startedUtc = startedUtc;
    }

    /// <summary>The set frame rate of the run.</summary>
    public int Fps { get; }

    /// <summary>
    /// The watch for a run; null for AMD's own capture ("amf"): unlike ddagrab and the window pipe it was never measured to
    /// repeat the picture of a still screen, so few pictures prove nothing there.
    /// </summary>
    public static FrameRateWatch? For(string capturePath, int fps, DateTime startedUtc)
        => capturePath == "amf" ? null : new FrameRateWatch(fps, startedUtc);

    /// <summary>True once per run: the newest <see cref="SegmentsInARow"/> segments are all slow.</summary>
    /// <param name="completed">The run's completed segments, oldest first.</param>
    /// <param name="measured">Pictures per second over those segments.</param>
    public bool ShouldReport(IReadOnlyList<SegmentPictures> completed, out double measured)
    {
        measured = 0;
        if (_reported || completed.Count < SegmentsInARow) return false;
        var newest = completed.Skip(completed.Count - SegmentsInARow).ToList();
        foreach (var s in newest)
        {
            if (s.Duration <= TimeSpan.Zero || s.EndUtc - s.Duration < _startedUtc + WarmUp) return false;
            if (s.Pictures / s.Duration.TotalSeconds >= MinShare * Fps) return false;
        }
        measured = newest.Sum(s => s.Pictures) / newest.Sum(s => s.Duration.TotalSeconds);
        return _reported = true;
    }
}
