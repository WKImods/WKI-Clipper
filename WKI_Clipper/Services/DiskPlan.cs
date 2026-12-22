using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace WKI_Clipper.Services;

public sealed record DiskDecision(int EffectiveSeconds, bool Shortened, bool CannotStart, long RequiredBytes, long UsableBytes);

/// <summary>What a given lookback would cost on the buffer drive (settings hint, pre-start check).</summary>
/// <param name="Limit">What a shortened or refused length fails on; null when it fits or nothing is known.</param>
public sealed record DiskForecast(int DurationSeconds, long RequiredBytes, long FreeBytes, string Drive,
                                  bool Known, DiskDecision Decision, LimitCause? Limit = null);

/// <summary>
/// Disk arithmetic for the replay ring. A 30-minute buffer is ~6.5 GB at the default quality and ~25 GB at
/// "very high" on an ultrawide, so the buffer must know what it costs before it starts - and shrink its
/// lookback instead of filling the drive. Pure, so every boundary is tested without a disk.
/// </summary>
public static class DiskPlan
{
    public static long WriteAllowance(long freeBytes, long cacheBytes, int maxDiskMB, int minimumFreeDiskMB)
        => Math.Max(0, Math.Min(((long)maxDiskMB << 20) - cacheBytes, freeBytes - ((long)minimumFreeDiskMB << 20)));

    /// <summary>
    /// Which of the two disk rules leaves less room for the ring: the size limit or the space that must stay free
    /// (<paramref name="cacheBytes"/> = our own segments, they are freed again).
    /// </summary>
    internal static LimitCause LimitOf(long freeBytes, long cacheBytes, int maxDiskMB, int minimumFreeDiskMB, string drive)
    {
        long limit = (long)maxDiskMB << 20;
        return limit <= freeBytes + cacheBytes - ((long)minimumFreeDiskMB << 20)
            ? new LimitCause(LookbackLimit.DiskLimit, limit, drive)
            : new LimitCause(LookbackLimit.DriveFull, freeBytes, drive);
    }

    /// <summary>
    /// What a new run may plan with (<see cref="Decide"/>'s usable bytes, <see cref="HeadroomBytes"/> included): the smaller of
    /// the size limit and the space above the reserve. <paramref name="reclaimableBytes"/> - our own segments on that volume -
    /// are given back while the new ring fills, so they count as free and not against the limit. <see cref="WriteAllowance"/>
    /// answers a different question, what may be written on top of them: planning with it charged a running ring for itself
    /// and shortened it at every warm restart.
    /// </summary>
    internal static long PlanningRoom(long freeBytes, long reclaimableBytes, int maxDiskMB, int minimumFreeDiskMB)
        => HeadroomBytes + Math.Max(0, Math.Min((long)maxDiskMB << 20, freeBytes + reclaimableBytes - ((long)minimumFreeDiskMB << 20)));

    internal static long OutputWriteAllowance(bool sameVolume, long cacheFree, long outputFree,
        int minimumFreeDiskMB, long writerHeadroom)
        => sameVolume
            ? Math.Max(0, Math.Min(cacheFree, outputFree) - ((long)minimumFreeDiskMB << 20) - writerHeadroom)
            : outputFree;

    public const long HeadroomBytes = 1L << 30;      // must stay free once the ring is full (pre-start rule)
    public const long LowSpaceBytes = 512L << 20;    // runtime guard trigger
    public const long CriticalBytes = 128L << 20;    // stop the buffer
    public const long WriteMarginBytes = 4L << 20;   // container indexes and the odd heavier second
    public const double Overhead = 1.10;             // container + CBR overshoot
    public const int PruneLagSeconds = 30;           // watchdog interval
    public const int AudioBitsPerSec = 192_000, EstimatedAudioTracks = 2;

    /// <summary>ceil(seg x (video + tracks x audio) / 8 x overhead): what one segment may weigh.</summary>
    public static long EstimateSegmentBytes(int segmentSeconds, long videoBitsPerSec)
    {
        double bitsPerSec = Math.Max(0, videoBitsPerSec) + (double)EstimatedAudioTracks * AudioBitsPerSec;
        return (long)Math.Ceiling(Math.Max(1, segmentSeconds) * bitsPerSec / 8.0 * Overhead);
    }

    /// <summary>
    /// Bytes per second the recording really produced, from the newest complete segments (ascending by end time).
    /// Null with fewer than four entries or no time span. The first entry only anchors the span: its bytes were
    /// written BEFORE its end time.
    /// </summary>
    public static long? ObservedBytesPerSecond(IReadOnlyList<(long Bytes, DateTime EndUtc)> newestAscending)
    {
        if (newestAscending is null || newestAscending.Count < 4) return null;
        double span = (newestAscending[^1].EndUtc - newestAscending[0].EndUtc).TotalSeconds;
        if (span <= 0) return null;
        long bytes = 0;
        for (int i = 1; i < newestAscending.Count; i++) bytes += newestAscending[i].Bytes;
        return (long)(bytes / span);
    }

    /// <summary>The larger of the estimate and 105 % of what was observed - an underestimated bitrate corrects itself.</summary>
    public static long SegmentBytes(long estimate, long? observedBps, int segmentSeconds)
    {
        if (observedBps is not { } o) return estimate;
        long observed = (long)Math.Ceiling(o * (double)Math.Max(1, segmentSeconds) * 1.05);
        return Math.Max(estimate, observed);
    }

    /// <summary>Segments the ring can hold on disk: pick + reserve + open segment + tail + prune lag.</summary>
    public static int RingSegments(int durationSeconds, int segmentSeconds)
    {
        var plan = RingPlan.Create(durationSeconds, segmentSeconds);
        int seg = Math.Max(1, segmentSeconds);
        return plan.PickCount + RingPlan.Reserve + 3 + (int)Math.Ceiling((double)PruneLagSeconds / seg);
    }

    /// <summary>
    /// What the disk guard wants free below the limits before the next segments are written: the seconds until its next look
    /// and ffmpeg's graceful stop.
    /// </summary>
    public static long WriterHeadroom(int segmentSeconds, long segmentBytes)
    {
        int seg = Math.Max(1, segmentSeconds);
        return (long)Math.Ceiling(Math.Max(0, segmentBytes) * ((double)Math.Max(8, 2 * seg) / seg)) + WriteMarginBytes;
    }

    /// <summary>
    /// The room a lookback needs below the limits. The full ring (without the prune lag of <see cref="RingSegments"/>) and
    /// <see cref="WriterHeadroom"/> always fit in: a length planned tighter than the guard allows would be cut as soon as the
    /// ring is full, grow back a minute later and be cut again.
    /// </summary>
    public static long RequiredBytes(int durationSeconds, int segmentSeconds, long segmentBytes)
    {
        long bytes = Math.Max(0, segmentBytes);
        long fullRing = (RingPlan.Create(durationSeconds, segmentSeconds).PickCount + RingPlan.Reserve + 3) * bytes;
        return Math.Max(RingSegments(durationSeconds, segmentSeconds) * bytes, fullRing + WriterHeadroom(segmentSeconds, bytes));
    }

    /// <summary>
    /// The configured length when it fits (required + headroom does not exceed what is usable); otherwise the
    /// largest offered length below it that fits (<see cref="DiskDecision.Shortened"/>); none fits means the
    /// buffer cannot start (<see cref="DiskDecision.CannotStart"/>, EffectiveSeconds 0).
    /// </summary>
    public static DiskDecision Decide(int configuredSeconds, int segmentSeconds, long segmentBytes, long usableBytes)
    {
        long requiredConfigured = RequiredBytes(configuredSeconds, segmentSeconds, segmentBytes);
        if (requiredConfigured + HeadroomBytes <= usableBytes)
            return new DiskDecision(configuredSeconds, false, false, requiredConfigured, usableBytes);

        int shorter = LongestBelow(configuredSeconds, segmentSeconds, segmentBytes, usableBytes);
        return new DiskDecision(shorter, shorter > 0, shorter == 0, requiredConfigured, usableBytes);
    }

    /// <summary>The longest offered length below <paramref name="seconds"/> that fits; 0 = none.</summary>
    public static int LongestBelow(int seconds, int segmentSeconds, long segmentBytes, long usableBytes)
    {
        for (int i = DurationText.Choices.Length - 1; i >= 0; i--)
        {
            int candidate = DurationText.Choices[i];
            if (candidate < seconds && RequiredBytes(candidate, segmentSeconds, segmentBytes) + HeadroomBytes <= usableBytes)
                return candidate;
        }
        return 0;
    }

    /// <summary>
    /// Free space above the reserve that must be left over before a shortened disk ring grows. Other programs move the free
    /// space all the time; a ring grown right up to the reserve would be shortened by the next download chunk. The size limit
    /// needs no such distance, nobody but the ring uses it.
    /// </summary>
    public const long GrowReserveBytes = 1L << 30;

    /// <summary>
    /// The longest length between <paramref name="currentSeconds"/> and <paramref name="configuredSeconds"/> a shortened ring
    /// may grow to; 0 = none. When to act on it is up to <see cref="GrowthWindow"/>.
    /// </summary>
    internal static int GrowTo(int currentSeconds, int configuredSeconds, int segmentSeconds, long segmentBytes,
        long freeBytes, long reclaimableBytes, int maxDiskMB, int minimumFreeDiskMB)
    {
        if (currentSeconds >= configuredSeconds) return 0;
        long usable = Math.Min(PlanningRoom(freeBytes, reclaimableBytes, maxDiskMB, minimumFreeDiskMB),
            PlanningRoom(freeBytes - GrowReserveBytes, reclaimableBytes, int.MaxValue, minimumFreeDiskMB));
        int to = Decide(configuredSeconds, segmentSeconds, segmentBytes, usable).EffectiveSeconds;
        return to > currentSeconds ? to : 0;
    }

    /// <summary>"6,5 GB" in the current culture; GB = 1024^3 (the Status page always counted like this).</summary>
    public static string FormatBytes(long bytes)
    {
        const double GB = 1024.0 * 1024 * 1024;
        const double TB = GB * 1024;
        var c = CultureInfo.CurrentCulture;
        if (bytes >= TB) return (bytes / TB).ToString("F2", c) + " TB";
        if (bytes >= GB) return (bytes / GB).ToString("F1", c) + " GB";
        return (bytes / (1024.0 * 1024)).ToString("F0", c) + " MB";
    }
}

internal delegate bool FreeSpaceProbe(string folder, out long freeBytes, out string drive, out string volume);

/// <summary>Free space of the drive a folder lives on. Network (UNC) and unknown drives report "unknown".</summary>
public static class DiskProbe
{
    /// <summary>False for UNC paths, relative paths and drives that are not ready; never throws.</summary>
    public static bool TryGetFreeSpace(string folder, out long freeBytes, out string drive)
        => TryGetFreeSpace(folder, out freeBytes, out drive, out _);

    internal static bool TryGetFreeSpace(string folder, out long freeBytes, out string drive, out string volume)
    {
        freeBytes = 0;
        drive = volume = "";
        try
        {
            if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder)) return false;
            string full = Path.GetFullPath(folder);
            string? root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return false;
            DirectoryInfo? existing = new(full);
            while (existing is not null && !existing.Exists) existing = existing.Parent;
            if (existing is null) return false;
            string path = existing.FullName;
            if (!Path.EndsInDirectorySeparator(path)) path += Path.DirectorySeparatorChar;
            var mount = new StringBuilder(32768);
            var identity = new StringBuilder(64);
            if (!GetVolumePathName(path, mount, mount.Capacity) ||
                !GetVolumeNameForVolumeMountPoint(mount.ToString(), identity, identity.Capacity) ||
                !GetDiskFreeSpaceEx(path, out long available, out _, out _)) return false;
            freeBytes = available;
            drive = mount.ToString().TrimEnd('\\');
            volume = identity.ToString();
            return true;
        }
        catch { return false; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathName(string fileName, StringBuilder volumePath, int bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string mount, StringBuilder volumeName, int bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out long available, out long total, out long free);

    /// <summary>
    /// The folder is not a link to somewhere else (true when it does not exist yet). Only the folder itself: the buffer deletes
    /// nothing but its own files directly in it, and a moved AppData or Documents above it is a normal Windows setup.
    /// </summary>
    internal static bool IsNoLink(string dir)
    {
        try
        {
            var folder = new DirectoryInfo(dir);
            return !folder.Exists || (folder.Attributes & FileAttributes.ReparsePoint) == 0;
        }
        catch { return false; }
    }

    public static bool TryCacheBytes(string dir, out long bytes, bool allowMissing = false)
    {
        bytes = 0;
        try
        {
            var directory = new DirectoryInfo(dir);
            if (!IsNoLink(dir)) return false;
            foreach (var file in directory.EnumerateFiles())
            {
                if (!BufferFolderRules.IsOwnBufferFile(file.Name)) continue;
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0) return false;
                bytes = checked(bytes + file.Length);
            }
            return true;
        }
        catch (DirectoryNotFoundException) { return allowMissing; }
        catch { return false; }
    }

    /// <summary>Total size of the buffer segments already in the folder: they get freed again once pruned.</summary>
    public static long OwnSegmentBytes(string dir)
    {
        long total = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "seg_*.mp4"))
            {
                if (!SegmentName.TryParseGeneration(Path.GetFileName(f), out _)) continue;
                try { total += new FileInfo(f).Length; } catch { }
            }
        }
        catch { }
        return total;
    }
}
