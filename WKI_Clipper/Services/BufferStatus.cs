using System;

namespace WKI_Clipper.Services;

/// <summary>Why the replay buffer holds less than the length the user set.</summary>
public enum LookbackLimit
{
    /// <summary>Not shortened.</summary>
    None,
    /// <summary>Too little free RAM: the buffer gave memory back. <see cref="BufferStatus.LimitBytes"/> = the free RAM last measured.</summary>
    LowRam,
    /// <summary>The length does not fit the RAM limit of the settings. <see cref="BufferStatus.LimitBytes"/> = that limit.</summary>
    RamLimit,
    /// <summary>The length does not fit the disk limit of the settings. <see cref="BufferStatus.LimitBytes"/> = that limit.</summary>
    DiskLimit,
    /// <summary>
    /// The buffer drive has too little free space (the reserve of the settings stays free).
    /// <see cref="BufferStatus.LimitBytes"/> = the free space last measured.
    /// </summary>
    DriveFull
}

/// <summary>What shortened the lookback, with the number and the drive (disk reasons only) to name it.</summary>
public sealed record LimitCause(LookbackLimit Reason, long Bytes, string Drive = "");

/// <summary>
/// The lookback in one immutable value for every page that shows it: what the user set, what is possible right now, what is
/// recorded already - and why possible is less than set. Read it once per refresh (<see cref="ReplayBufferService.Status"/>).
/// </summary>
/// <param name="Running">The buffer records right now.</param>
/// <param name="ConfiguredSeconds">The length the ring is meant to hold: the longest of the standard length and every game's own.</param>
/// <param name="PossibleSeconds">The length it can hold right now; 0 = it had to stop because not even the shortest fits.</param>
/// <param name="FilledSeconds">Footage a save would find now; grows up to <paramref name="PossibleSeconds"/>.</param>
/// <param name="Reason"><see cref="LookbackLimit.None"/> exactly when possible is not less than configured.</param>
/// <param name="LimitBytes">The number that belongs to the reason (see <see cref="LookbackLimit"/>); 0 without one.</param>
/// <param name="Drive">The buffer drive ("C:") for the two disk reasons, otherwise empty.</param>
public sealed record BufferStatus(bool Running, int ConfiguredSeconds, int PossibleSeconds, int FilledSeconds,
    LookbackLimit Reason, long LimitBytes, string Drive)
{
    /// <summary>Less is possible than the user set.</summary>
    public bool Shortened => PossibleSeconds < ConfiguredSeconds;

    /// <param name="ramCapSeconds">The lookback the RAM allows, 0 = no cap (likewise <paramref name="diskCapSeconds"/>).</param>
    /// <param name="stoppedBy">Set when the buffer had to stop because not even the shortest length fits.</param>
    internal static BufferStatus From(bool running, int configuredSeconds, int filledSeconds, int ramCapSeconds, LimitCause? ramCause,
        int diskCapSeconds, LimitCause? diskCause, LimitCause? stoppedBy = null)
    {
        int possible = configuredSeconds;
        LimitCause? cause = null;
        Apply(ramCapSeconds, ramCause);
        Apply(diskCapSeconds, diskCause);
        if (!running && stoppedBy is not null)
        {
            possible = 0;
            cause = stoppedBy;
        }
        return new BufferStatus(running, configuredSeconds, possible, Math.Clamp(filledSeconds, 0, possible),
            cause?.Reason ?? LookbackLimit.None, cause?.Bytes ?? 0, cause?.Drive ?? "");

        void Apply(int cap, LimitCause? why)
        {
            if (cap <= 0 || cap >= possible) return;
            possible = cap;
            cause = why;
        }
    }
}
