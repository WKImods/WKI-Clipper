using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WKI_Clipper.Models;
using WKI_Clipper.Native;

namespace WKI_Clipper.Services;

/// <summary>
/// Runs ffmpeg in segment mode permanently while enabled. On SaveLast(),
/// concatenates the most recent N segments into a single MP4 in the clips folder.
///
/// Lifecycle is serialized through <see cref="_lifecycleLock"/> so overlapping
/// Start/Stop/Restart requests (settings sliders, game-detection events, the
/// watchdog, hotkeys) can never spawn two ffmpeg processes writing the same
/// segment files. Settings-driven restarts go through <see cref="RequestRestart"/>
/// which coalesces bursts into a single restart.
///
/// Restarts do NOT wipe the buffer directory: each ffmpeg run writes a fresh
/// segment "generation" (seg_{gen}_NN.mp4) and old generations survive so a clip
/// saved right after a restart still contains the seconds recorded before it.
/// </summary>
public sealed class ReplayBufferService : IDisposable
{
    private readonly SettingsService _settings;
    private readonly BufferFolderRecord _record;
    private FFmpegService? _ffmpeg;
    private FFmpegService? _concatFfmpeg;
    private AudioTrackSet? _audio;
    private WgcWindowCapture? _wgc;
    private VideoPipeService? _videoPipe;
    private CancellationTokenSource? _watchdogCts;
    private string _bufferDir = "";
    private string _segmentPattern = "";
    // The buffer folder of the previous StartCore in this process (the registry record covers earlier runs).
    private string _lastBufferDir = "";
    // StartCore runs on every warm restart; the unsafe-folder warning is logged once.
    private bool _bufferFolderWarned;


    // Serializes every lifecycle transition (Start/Stop/Restart).
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    // Increments on each warm restart so a new ffmpeg run writes new filenames
    // instead of clearing/overwriting the previous run's segments.
    private int _generation = -1;
    // Set on cold start; SaveLast/AvailableSeconds only consider segments from
    // this session, so stragglers from a previous run (e.g. locked files a cold
    // ClearBufferDir couldn't delete) can never be spliced into a clip.
    private DateTime _sessionStartUtc = DateTime.MinValue;
    // What each generation recorded (window+size or monitor+size, and how it was encoded). F9 only ever
    // concatenates segments of the CURRENT identity - a freecam window switch can never splice two
    // windows/resolutions/codecs into one clip, and after a quick A→B→A detour the earlier A-segments
    // are still usable.
    private readonly ConcurrentDictionary<int, GenerationInfo> _generations = new();
    private volatile SegmentIdentity? _currentIdentity;
    // The source the last StartCore started. Kept by StopCoreAsync (which empties CurrentPlan): a warm restart stops first
    // and decides about the session reset only afterwards.
    private CaptureSource? _lastStartedSource;
    // One notice per fallback transition (decision 4), across all runs; used under _lifecycleLock.
    private readonly CaptureNoticeTracker _notices = new();
    // Automatic restarts after display-caused ffmpeg exits (R2, R8), across all runs.
    private readonly AutoRestartLedger _autoRestarts = new();
    // The buffer was started and not stopped since (Toggle off, a pause for a manual recording, the settings switch and a
    // full drive all stop it). Written under _lifecycleLock. An automatic restart only brings back a buffer that is still wanted.
    private volatile bool _wantedOn;
    private volatile bool _autoRestartPending;
    // An unexpected ffmpeg exit is being handled: from the first moment until OnUnexpectedExit decided (the run is let go and
    // its last stderr lines are awaited in between) the buffer counts as coming back.
    private volatile bool _exitPending;
    // The buffer is wanted but not running for a display reason - no monitor to start on, or display-caused exits beyond
    // the restart bound: the next settled display change starts it again (RequestRevive).
    private volatile bool _waitingForDisplay;
    // "dda", "amf" or "wgc" of the running (or last) run.
    private volatile string? _capturePath;
    // Pauses of the buffer for manual recordings: they explain a hole in a stitched clip.
    private readonly object _suspendLock = new();
    private readonly List<SuspendInterval> _suspensions = new();
    private const int MaxSuspensions = 64;
    // Trailing-debounce for coalescing restart bursts.
    private readonly object _debounceLock = new();
    private CancellationTokenSource? _restartDebounceCts;
    // Reentrancy guard for SaveLastAsync (0 = idle, 1 = saving).
    private int _saving;
    private readonly object _diskFilesGate = new();
    private HashSet<string>? _diskPins;
    // Progress of the running clip save (null when none) - the busy text of a second F8/F9 reads it.
    private volatile SaveProgressInfo? _currentSave;
    // When the current generation's ffmpeg started — the stall check needs a grace period.
    private DateTime _genStartedUtc = DateTime.MaxValue;
    // Watchdog only: starts in a row that never delivered a picture, and whether the sleeping monitor was announced.
    private int _noPictureStreak;
    private bool _sleepAnnounced;
    // Watchdog only: whether the running ffmpeg keeps up with the set frame rate; null when that cannot be told.
    private FrameRateWatch? _rateWatch;
    // The settings the user was told about: every Alt-Tab in Auto mode starts a new run, the hint comes once.
    private string? _rateHintFor;
    // The ring the RUNNING ffmpeg was started with. Settings change instantly but segment_wrap is
    // fixed until the debounced restart, so picks and prune must be sized from this, not from
    // the settings alone. A reference (RingPlan is a class) so another thread never sees a torn plan.
    private volatile RingPlan _runningRing = RingPlan.Create(60, 5);
    // The ring, the identity and the generation of the RUNNING ffmpeg as one reference: a save reads it once and works
    // with that snapshot throughout. Reading the three separately (or the identity again for every file) lets a warm
    // restart in the middle of a scan - Alt-Tab in Auto mode - change the answer halfway and mix two recordings.
    private volatile BufferEpoch? _epoch;
    // The registry record is trusted once per process (the first start). If the write keeps failing, every
    // later start would otherwise look like a folder move and empty the folder in use.
    private bool _recordChecked;
    // Ends waits that must not outlive the service (the old-folder cleanup waits for a running save).
    private readonly CancellationTokenSource _disposeCts = new();
    // The longest lookback the buffer drive can hold (0 = no decision yet). Decided at every (re)start and by
    // the low-space guard; min'ed with the configured length in EffectiveDurationSeconds.
    private volatile int _diskCapSeconds;
    private volatile bool _diskLimited;
    // Why the disk ring is shorter than configured, and why the buffer had to stop when not even the shortest length fits.
    private volatile LimitCause? _diskCause;
    private volatile LimitCause? _stopCause;
    private int _lastAnnouncedCap = -1;
    private readonly GrowthWindow _diskGrowth = new();
    // One toast per session for a drive that fills up while recording.
    private bool _diskCutAnnounced;
    // Why the buffer folder cannot take a disk ring, set at every start; null = it can. A RAM buffer runs without it.
    private volatile string? _folderProblem;
    // The buffer had to stop for a full drive: none of its segments may stay behind (read by the prune, a start clears it).
    private volatile bool _dropDiskRing;
    // What the disk ring occupies at the running lookback (status line).
    private long _diskRingBytes;
    private sealed record SaveReservation(string Volume, long Bytes, string Part, string? Intermediate)
    {
        public long RemainingBytes => Math.Max(0, Bytes - OutputLength(Part)
            - (Intermediate is null ? 0 : OutputLength(Intermediate)));
    }

    private SaveReservation? _saveReservation;
    // Restarts after a failed source, picture and sound apart: a headset with a loose contact must not use up the restarts
    // the picture may need.
    private readonly CaptureRecoveryBudget _sourceRecovery = new();
    private readonly CaptureRecoveryBudget _audioRecovery = new();
    private int _faultedGeneration = -1;
    // Set when the sound failed too often: the next run records silence instead (once), with the reason for the user.
    private string? _soundOffReason;
    private bool _soundOffAnnounced;
    // Audio tracks of the last run that had sound.
    private int _audioTracks;

    // ---- RAM ring ----
    // The in-memory ring of this session; null while the buffer records to disk. Like the segment files it outlives
    // warm restarts (Alt-Tab, settings, a manual recording); a cold start empties it, switching the buffer off or to the
    // disk releases it.
    private MemorySegmentStore? _memory;
    private MemoryBufferFeed? _memoryFeed;
    // The storage decision of the running (or last) run and the settings it was made from: a warm restart with the same
    // settings keeps the store, so an Alt-Tab never flips RAM/disk and starts the lookback over.
    private StorageDecision? _storage;
    private string? _storageKey;
    // The disk settings the last storage decision saw. Not part of _storageKey: only a RAM ring that is short because of the
    // disk is decided anew when they change - a healthy disk ring would lose its lookback over a lowered limit.
    private (int MaxDiskMB, int MinimumFreeDiskMB, string Folder) _storageDisk;
    private volatile int _memoryCapSeconds;
    private volatile bool _memoryLimited;
    private volatile LimitCause? _memoryCause;
    private bool _lowMemoryAnnounced;
    private bool _recentLowMemoryAnnounced;
    private bool _tempSweepDone;
    private bool _codecFallbackLogged;
    // Low-RAM guard hysteresis: when it last cut, and the gen-2 collection count right after that cut.
    private DateTime _memoryCutUtc = DateTime.MinValue;
    private int _memoryCutGen2 = -1;
    private int _guarding;
    private readonly GrowthWindow _memoryGrowth = new();
    private static readonly TimeSpan MemoryGuardInterval = TimeSpan.FromSeconds(3);
    /// <summary>After a cut the OS needs a moment to show the freed RAM; a second cut waits at least this long.</summary>
    private static readonly TimeSpan MemoryCutSettle = TimeSpan.FromSeconds(10);

    public bool IsRunning => _ffmpeg?.IsRunning ?? false;

    /// <summary>Where the running buffer keeps its ring; null when it is not running.</summary>
    public BufferStorageKind? StorageKind => IsRunning ? _storage?.Kind : null;

    /// <summary>RAM the ring holds right now (RAM mode) or the fixed size of the disk ring (disk mode).</summary>
    public long StorageBytes => _storage?.Kind switch
    {
        BufferStorageKind.Memory => _memory?.BytesInUse ?? 0,
        BufferStorageKind.Disk => _diskRingBytes,
        _ => 0
    };

    /// <summary>True while the RAM lookback runs shorter than configured (budget or free RAM).</summary>
    public bool MemoryLimited => _memoryLimited;

    /// <summary>"Zwischenspeicher: …" for the status pages; null when the buffer is off.</summary>
    public string? StorageLine => StorageKind is { } kind ? BufferStoragePlanner.StatusLine(kind, StorageBytes) : null;
    /// <summary>The capture plan the running buffer resolved (for honest UI). Null when stopped.</summary>
    public CaptureTargetResolver.CapturePlan? CurrentPlan { get; private set; }

    /// <summary>The source the last start recorded; unlike <see cref="CurrentPlan"/> it is kept while the buffer is stopped.</summary>
    internal CaptureSource? LastStartedSource => _lastStartedSource;

    /// <summary>The display topology plans are resolved on; null = <see cref="DisplayTopologyCache.Shared"/> (tests set their own).</summary>
    internal DisplayTopologyCache? Topology { get; set; }

    /// <summary>
    /// When the display configuration last changed (the display watcher sets it); null or a null answer = no change known.
    /// An ffmpeg exit within <see cref="DisplayRestartPolicy.DisplayChangeWindow"/> of it counts as caused by the display.
    /// </summary>
    public Func<DateTime?>? LastDisplayChangeUtc { get; set; }

    /// <summary>How long an automatic restart waits for the display to settle - after its last event (tests shorten it).</summary>
    internal TimeSpan AutoRestartDelay { get; set; } = DisplayRestartPolicy.RestartDelay;

    /// <summary>The longest an automatic restart waits on top of <see cref="AutoRestartDelay"/> for a display that keeps changing.</summary>
    internal TimeSpan AutoRestartMaxWait { get; set; } = DisplayRestartPolicy.MaxSettleWait;

    /// <summary>
    /// Whether the input desktop is this session's (<see cref="InputDesktop"/>): an automatic restart waits while the lock
    /// screen or a UAC prompt has it - the capture would fail at once (tests replace it).
    /// </summary>
    internal Func<bool> InputDesktopAvailable { get; set; } = InputDesktop.IsAvailable;

    /// <summary>The free RAM the storage decision and the low-RAM guard see, and the clock of the guards (tests set their own).</summary>
    internal Func<RamStatus?> ReadRam { get; set; } = PhysicalMemory.Read;
    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>The free space the disk plan and the disk guard see (tests set their own).</summary>
    internal FreeSpaceProbe ProbeFreeSpace { get; set; } = DiskProbe.TryGetFreeSpace;

    /// <summary>
    /// Tests: replaces starting the run (storage, audio, ffmpeg) once its plan is resolved; the run then counts as started
    /// (<see cref="CurrentPlan"/>, the last started source) without an ffmpeg.
    /// </summary>
    internal Action<CaptureTargetResolver.CapturePlan>? StartRunOverride { get; set; }

    /// <summary>
    /// An automatic restart after a display-caused ffmpeg exit is on its way (or an unexpected exit is still being
    /// handled): no ffmpeg runs for a moment, but the buffer is still on - a toggle turns it off, a manual recording pauses it.
    /// </summary>
    public bool AutoRestartPending => _autoRestartPending || _exitPending;
    public string? AudioWarning { get; private set; }

    /// <summary>
    /// The buffer is on but does not run for a display reason (no monitor the capture reaches, or display-caused exits beyond
    /// the restart bound): it starts again by itself on the next settled display change (<see cref="RequestRevive"/>). A
    /// manual recording pauses it like a running one, so it cannot start next to the recording.
    /// </summary>
    public bool WaitingForDisplay => _waitingForDisplay && _wantedOn && !IsRunning;

    /// <summary>"dda", "amf" or "wgc" while a run records; null when none does.</summary>
    internal string? RunningCapturePath => IsRunning ? _capturePath : null;

    /// <summary>
    /// The monitor that should be recorded cannot be and the primary is recorded instead (a warning, raised once per
    /// transition and again when the reason changes), or it is recorded again (an info, once). Raised under the lifecycle
    /// lock from whatever thread starts the buffer.
    /// </summary>
    public event EventHandler<CaptureNoticeInfo>? CaptureNotice;
    public event EventHandler<ReplaySavedInfo>? ReplaySaved;
    public event EventHandler<string>? GifSaved;             // final gif path
    public event EventHandler<string>? BufferError;
    public event EventHandler<string>? BufferInfo;           // non-error notices (save busy, restarting)
    public event EventHandler<bool>? BufferStateChanged;     // true=running
    /// <summary>
    /// A clip/GIF save passed every guard and is about to run. Raised at the key press, not when the
    /// file is done - a long clip takes a while to write and the feedback belongs to the press.
    /// </summary>
    public event EventHandler<SaveKind>? SaveStarted;
    /// <summary>A save was refused or failed (busy, buffer off, no material, stale, aborted, ffmpeg failure).</summary>
    public event EventHandler<SaveFailure>? SaveFailed;
    /// <summary>Progress of a running clip save, about once a second (raised from a worker thread).</summary>
    public event EventHandler<SaveProgressInfo>? SaveProgress;

    public ReplayBufferService(SettingsService settings) : this(settings, new BufferFolderRecord()) { }

    internal ReplayBufferService(SettingsService settings, BufferFolderRecord record)
    {
        _settings = settings;
        _record = record;
    }

    // Subscribers (sound cues) must never be able to break a save.
    private void SignalStarted(SaveKind kind)
    {
        try { SaveStarted?.Invoke(this, kind); }
        catch (Exception ex) { Logger.Warn("SaveStarted handler threw: " + ex.Message); }
    }

    private void SignalFailed(SaveKind kind, SaveFailureReason reason)
    {
        try { SaveFailed?.Invoke(this, new SaveFailure(kind, reason)); }
        catch (Exception ex) { Logger.Warn("SaveFailed handler threw: " + ex.Message); }
    }

    private void SignalProgress(SaveProgressInfo info)
    {
        try { SaveProgress?.Invoke(this, info); }
        catch (Exception ex) { Logger.Warn("SaveProgress handler threw: " + ex.Message); }
    }

    /// <summary>
    /// The length the RING is sized for: every sizing and keying site (ring plan, disk plan, RAM decision, age limit,
    /// forecasts) uses this, never a per-clip length. It is the LONGEST of the standard F9 length and every game's own
    /// length (<see cref="EffectiveSettings.LongestClipSeconds(WKI_Clipper.Models.AppSettings)"/>), so the ring never
    /// resizes - and never restarts the capture - when another game comes to the front; each press saves its own length
    /// (<see cref="ResolvePressClip"/>).
    /// </summary>
    public int RingLookbackSeconds => EffectiveSettings.LongestClipSeconds(_settings.Current);

    /// <summary>
    /// Per-press clip length override (seconds), read on the calling thread when F9 is pressed; null or a non-positive
    /// answer = the length of <see cref="GameExeAtPress"/>'s game (its profile, else the standard length). Never more
    /// than <see cref="EffectiveDurationSeconds"/>: the ring holds nothing older.
    /// </summary>
    public Func<int>? ClipSecondsAtPress { get; set; }

    /// <summary>
    /// The exe of the game in front at the key press (null = none or not recognised), read on the calling thread at the
    /// same moment as <see cref="ResolveGameAtPress"/>. Decides which profile's F9 length the press uses and what the
    /// log says about it; without it every press uses the standard length.
    /// </summary>
    public Func<string?>? GameExeAtPress { get; set; }

    /// <summary>
    /// The lookback the buffer actually holds: <see cref="RingLookbackSeconds"/> or, when the buffer drive or the RAM is
    /// too small for it, the shorter length decided at the last (re)start / by the low-RAM guard.
    /// </summary>
    public int EffectiveDurationSeconds
    {
        get
        {
            int configured = RingLookbackSeconds;
            int cap = _diskCapSeconds;
            int effective = cap > 0 ? Math.Min(configured, cap) : configured;
            int memCap = _memoryCapSeconds;
            return memCap > 0 ? Math.Min(effective, memCap) : effective;
        }
    }

    /// <summary>True while the lookback runs shorter than configured because the buffer drive is too small.</summary>
    public bool DiskLimited => _diskLimited;

    /// <summary>
    /// Configured, possible and recorded lookback with the reason for a shortening, for the pages that show it. Counts the
    /// ring (<see cref="AvailableSeconds"/>), so read it once per refresh.
    /// </summary>
    public BufferStatus Status => BufferStatus.From(IsRunning, RingLookbackSeconds, AvailableSeconds(),
        _memoryCapSeconds, _memoryCause, _diskCapSeconds, _diskCause, _stopCause);

    /// <summary>Cold start: clears the buffer directory and starts a fresh generation.</summary>
    public void Start() => _ = StartInternalAsync(clearHistory: true);

    /// <summary>
    /// True while something else needs the capture hardware exclusively (a manual
    /// recording). The buffer then stays down even if a debounced restart fires.
    /// </summary>
    public bool Suspended { get; private set; }

    /// <summary>
    /// Steps aside for a manual recording. AMF's capture component only allows one
    /// instance — a second one fails outright — and running two capture+encode pipelines
    /// at once was costing far more in-game FPS than anything else the app does.
    /// </summary>
    public async Task SuspendAsync()
    {
        Suspended = true;
        lock (_suspendLock)
        {
            _suspensions.Add(new SuspendInterval(DateTime.UtcNow, null));
            while (_suspensions.Count > MaxSuspensions) _suspensions.RemoveAt(0);
        }
        await StopAsync().ConfigureAwait(false);
        // The RAM ring outlives the pause (its footage goes into the next clip), so its low-RAM guard has to as well -
        // the stopped watchdog no longer runs it, and a recording is exactly when the game needs memory.
        if (_memory is not null) StartSuspendGuard();
    }

    private CancellationTokenSource? _suspendGuardCts;

    private void StartSuspendGuard()
    {
        _suspendGuardCts?.Cancel();
        var cts = new CancellationTokenSource();
        _suspendGuardCts = cts;
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested && Suspended && _memory is not null)
            {
                try
                {
                    await Task.Delay(MemoryGuardInterval, token).ConfigureAwait(false);
                    GuardMemory();
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { Logger.Warn("RAM guard during pause failed: " + ex.Message); }
            }
        }, token);
    }

    private void StopSuspendGuard()
    {
        try { _suspendGuardCts?.Cancel(); } catch { }
        _suspendGuardCts = null;
    }

    /// <summary>Comes back after the recording, keeping the segments from before the pause.</summary>
    public void Resume()
    {
        Suspended = false;
        StopSuspendGuard();
        lock (_suspendLock)
        {
            int last = _suspensions.Count - 1;
            if (last >= 0 && _suspensions[last].ToUtc is null)
                _suspensions[last] = _suspensions[last] with { ToUtc = DateTime.UtcNow };
        }
        _ = StartInternalAsync(clearHistory: false);
    }

    private SuspendInterval[] SuspensionsSnapshot()
    {
        lock (_suspendLock) return _suspensions.ToArray();
    }

    private async Task StartInternalAsync(bool clearHistory)
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposeCts.IsCancellationRequested || IsRunning) return;
            if (Suspended) return;
            if (!_settings.Current.ReplayBuffer.Enabled) return;
            _wantedOn = true;
            // A start somebody asked for gets its answer, also while the buffer already waits for a monitor (only the
            // automatic attempts stay quiet then).
            _waitingForDisplay = false;
            StartCore(clearHistory);
        }
        finally { _lifecycleLock.Release(); }
    }

    /// <summary>
    /// The buffer folder to use now, always a fully qualified path: the configured one, unless it is not a real folder
    /// ("D:", "D:\", a relative path), is the program's own folder, or overlaps the clips/screenshots folder - then the
    /// default, for this run. The settings file is left alone; the Paths page tells the user.
    /// </summary>
    private string ResolveBufferDir(bool warn)
    {
        var output = _settings.Current.Output;
        var bufferFolder = PathRules.SafeBufferFolder(output.BufferFolder, output.ClipsFolder, output.ScreenshotsFolder,
            PathRules.DefaultBufferFolder, PathRules.InstallDirectory);
        if (warn && !string.Equals(bufferFolder, output.BufferFolder, StringComparison.Ordinal) && !_bufferFolderWarned)
        {
            _bufferFolderWarned = true;
            var problem = PathRules.BufferFolderProblem(output.BufferFolder, PathRules.InstallDirectory);
            var why = problem switch
            {
                FolderProblem.NotFullyQualified => "it is not a full path (a bare drive or relative path means different folders to ffmpeg and to this program)",
                FolderProblem.DriveRoot => "it is the root of a drive",
                FolderProblem.InstallDirectory => "it is the program's own folder (or inside it)",
                _ => "it is the clips or screenshots folder (or inside it): its segments would show up as clips"   // a segment every few seconds
            };
            Logger.Warn($"ReplayBuffer: buffer folder '{output.BufferFolder}' is not usable - {why} - using '{SettingsService.ExpandPath(bufferFolder)}' instead for this run");
        }
        return SettingsService.ExpandPath(bufferFolder);
    }

    /// <summary>
    /// The segment muxer's output pattern. Fully qualified on purpose: ffmpeg runs in its own directory, so a relative
    /// folder would put the ring where this program never looks.
    /// </summary>
    internal static string SegmentPatternFor(string bufferDir, int generation)
        => Path.Combine(Path.GetFullPath(bufferDir), $"seg_{generation}_%02d.mp4");

    /// <summary>
    /// Cold start: a fresh session. The generation number keeps counting - it is never reused within a process, because
    /// a save that is still reading seg_N_* when the buffer is switched off and on would otherwise find the new run
    /// writing over the very files it is about to open. The old segments are deleted here only while no save runs;
    /// otherwise the session start (everything older is unusable) lets the retention rules remove them once the
    /// save is over (<see cref="PruneAfterSave"/>).
    /// </summary>
    private void ResetHistoryForColdStart()
    {
        lock (_diskFilesGate)
        {
            if (_saving == 0)
                ClearBufferDir(_bufferDir);
            else
                Logger.Info("ReplayBuffer: a clip is still being written - the old segments are removed after it.");
        }
        CleanStaleClipParts();
        _generation++;
        _sessionStartUtc = DateTime.UtcNow;
        _generations.Clear();
        _lastAnnouncedCap = -1;
        // A save that still copies pinned RAM segments keeps them until it is done.
        if (_memory is { } mem && mem.BytesInUse > 0)
        {
            mem.Clear();
            CollectFreedMemory();
        }
        _storage = null;
        _storageKey = null;
        _memoryCapSeconds = 0;
        _memoryLimited = false;
        _memoryCause = null;
        _lowMemoryAnnounced = false;
        // A start of its own is a new episode: its first start without a picture gets the toast again, a sleeping monitor its notice.
        _noPictureStreak = 0;
        _sleepAnnounced = false;
        _rateHintFor = null;
        _soundOffReason = null;
        _soundOffAnnounced = false;
        _diskCutAnnounced = false;
    }

    /// <summary>Finds the buffer folder and creates it if needed. Returns why it cannot be used, null when it can.</summary>
    private string? PrepareBufferFolder()
    {
        lock (_diskFilesGate) _bufferDir = ResolveBufferDir(warn: true);
        if (!SafeCacheLocation(_bufferDir))
            return L.T("Unsicherer Pufferpfad. Bitte einen eigenen lokalen Ordner auswählen.",
                       "Unsafe cache path. Please select a dedicated local folder.");
        if (Directory.Exists(_bufferDir) && !IsOurFolder(_bufferDir))
        {
            lock (_diskFilesGate) _bufferDir = Path.Combine(_bufferDir, "WKI_ReplayCache");
            if (!SafeCacheLocation(_bufferDir) || Directory.Exists(_bufferDir) && !IsOurFolder(_bufferDir))
                return L.T("Der Cache-Unterordner ist bereits belegt. Bitte einen anderen Ordner auswählen.",
                           "The cache subfolder is already in use. Please select another folder.");
        }
        // A folder this app creates is its own and may be hidden; a folder the user picked that already exists is not.
        if (Directory.Exists(_bufferDir)) return null;
        try
        {
            Directory.CreateDirectory(_bufferDir);
            _record.AddCreated(_bufferDir);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn($"ReplayBuffer: could not create cache folder '{_bufferDir}': {ex.Message}");
            return L.T("Pufferordner konnte nicht angelegt werden. Prüfe Pfad und Schreibrechte.",
                       "Could not create the cache folder. Check the path and write permissions.");
        }
    }

    // Assumes _lifecycleLock is held.
    private void StartCore(bool clearHistory)
    {
        bool wasWaiting = _waitingForDisplay;
        _waitingForDisplay = false;
        _folderProblem = PrepareBufferFolder();
        if (_folderProblem is { } problem)
        {
            // Automatic decides below whether this run needs the folder at all.
            if (_settings.Current.ReplayBuffer.StorageMode == BufferStorageMode.Disk || !MpegTs.SupportsCodec(_settings.Current.Video.Codec))
            {
                BufferError?.Invoke(this, problem);
                return;
            }
            Logger.Warn($"ReplayBuffer: buffer folder '{_bufferDir}' is not usable, only the RAM is left - {problem}");
        }

        // A moved buffer folder: the new one starts fresh, the old one (gigabytes at 30 minutes) is emptied.
        bool folderMoved = _folderProblem is null && HandleBufferFolderChange();

        // Resolve the single capture plan (video monitor + audio route) FIRST, so
        // we can tell whether the capture target changed across a warm restart.
        // Same resolver as manual recording + the status UI, so F9 clips exactly
        // what the UI advertises. Resolved once per generation → pinned; alt-tab
        // does not restart the buffer, so the clip stays on the game's monitor.
        CaptureTargetResolver.CapturePlan plan;
        try
        {
            plan = CaptureTargetResolver.Resolve(_settings.Current.Capture, _settings.Current, Topology);
        }
        catch (InvalidOperationException ex)
        {
            // No monitor the capture can reach: nothing to record - say why instead of staying off without a word, once.
            // The buffer stays wanted: the next settled display change starts it (RequestRevive). The plan of a run that
            // died before this restart is no longer recorded.
            CurrentPlan = null;
            _waitingForDisplay = true;
            Logger.Warn($"ReplayBuffer: not starting - {ex.Message}{Environment.NewLine}{TopologyNow().Dump()}");
            if (!wasWaiting)
                BufferError?.Invoke(this, ex.Message + L.T(" Der Buffer startet von selbst, sobald ein Monitor erreichbar ist.",
                                                           " The buffer starts by itself once a monitor can be reached."));
            return;
        }
        var topology = TopologyNow();

        if (clearHistory)
        {
            ResetHistoryForColdStart();
        }
        else
        {
            _generation++;
            // If the target MONITOR changed (e.g. the game launched on another
            // monitor, the chosen one is gone), the previous segments are other footage.
            // Start a fresh save-window so they can never be spliced into a clip
            // (which would give wrong footage or break the stream-copy concat).
            // Compared with the last STARTED source: the stop of this warm restart already emptied CurrentPlan.
            if (SessionRules.ShouldResetSession(_lastStartedSource, plan.Source, folderMoved))
                _sessionStartUtc = DateTime.UtcNow;
        }

        if (StartRunOverride is { } fake)
        {
            CurrentPlan = plan;
            _lastStartedSource = plan.Source;
            AnnounceNotice(plan, topology);
            fake(plan);
            return;
        }

        // A reader of a run that died on its own (no StopCore since) has reached the end of its stream by now.
        DisposeMemoryFeed();

        // RAM or disk for this run, then: does the lookback fit there? Decided before anything is started.
        _stopCause = null;
        _dropDiskRing = false;
        _diskGrowth.Reset();
        var storage = DecideStorage(clearHistory);
        bool memoryMode = storage.Kind == BufferStorageKind.Memory && _memory is not null;
        if (memoryMode)
        {
            _diskCapSeconds = 0;
            _diskLimited = false;
            _diskCause = null;
        }
        else if (_folderProblem is { } unusable)
        {
            BufferError?.Invoke(this, unusable);
            return;
        }
        else if (!DecideDiskPlan(plan))
        {
            // A warm restart on a drive that filled up: the ring of the run before is of no use any more, and it is in the way.
            if (_stopCause is { } full) DropDiskRing(full);
            return;
        }

        CurrentPlan = plan;
        _lastStartedSource = plan.Source;
        AnnounceNotice(plan, topology);

        _segmentPattern = SegmentPatternFor(_bufferDir, _generation);
        var ring = CurrentRingPlan();
        _runningRing = ring;
        int segSec = ring.SegmentSeconds;
        Logger.Info($"ReplayBuffer.Start: gen={_generation}, cold={clearHistory}, video='{plan.VideoLabel}', audio='{plan.AudioLabel}' (output={plan.Source.OutputIndex}, pid={plan.AudioPid?.ToString() ?? "null"}), lookback={DurationText.Format(EffectiveDurationSeconds)}");

        // Audio pipe first (named pipe must exist before ffmpeg opens it).
        // If audio init fails, fall back to video-only.
        _audio = new AudioTrackSet(_settings.Current, plan.SysMode, plan.AudioPid);
        AudioWarning = null;
        int captureGeneration = _generation;
        _audio.SourceFailed += reason => SourceFailed(captureGeneration, reason, audio: true);
        IReadOnlyList<string>? audioArgs = TakeSilentAudio();
        if (audioArgs is not null)
        {
            _audio.Dispose();
            _audio = null;
        }
        else if (_audio.HasAnyAudio())
        {
            bool ok = _audio.Start();
            AudioWarning = _audio.LastError;
            if (ok)
            {
                audioArgs = _audio.PipeArgs;
                _audioTracks = audioArgs.Count;
            }
            else
            {
                Logger.Warn("ReplayBuffer: audio pipe failed to start, continuing with video only. " + _audio.LastError);
                BufferError?.Invoke(this, L.T("Audio init fehlgeschlagen — ", "Audio init failed — ") + (_audio.LastError ?? L.T("unbekannt", "unknown")));
                _audio.Dispose();
                _audio = null;
            }
        }

        // Occlusion-proof WGC window capture when the plan targets a window —
        // the clip stays on the game even when another window covers it. Any
        // failure falls back to monitor ddagrab (plan.Source).
        string? videoArgs = null;
        if (plan.UseWgc)
        {
            try
            {
                _wgc = new WgcWindowCapture(plan.Hwnd);
                _videoPipe = new VideoPipeService(_wgc, _settings.Current.Video.Framerate);
                _videoPipe.Start();
                videoArgs = _videoPipe.FFmpegInputArgs;

                var ownWgcLocal = _wgc;
                _wgc.TargetInvalidated += reason =>
                {
                    if (_wgc != ownWgcLocal) return;
                    // Window closed or resized (e.g. F5 → fullscreen): rawvideo
                    // needs a fixed WxH, so re-resolve + restart (history-
                    // preserving; falls back to monitor if the window is gone).
                    Logger.Info($"ReplayBuffer: WGC-Ziel ungültig ({reason}) — richte neu aus");
                    WindowTargetLost(captureGeneration, reason, ownWgcLocal.Failed);
                };
                _wgc.Start();
            }
            catch (Exception ex)
            {
                Logger.Warn("WGC init failed — falling back to monitor capture: " + ex.Message);
                try { _videoPipe?.Dispose(); } catch { }
                try { _wgc?.Dispose(); } catch { }
                _videoPipe = null;
                _wgc = null;
                videoArgs = null;
            }
        }

        // Record this generation's identity - F9 only concatenates segments of the SAME identity: the same
        // source (window+size or monitor+size) AND the same encoding (codec, fps, resolution, audio tracks,
        // capture path, keyframes). A codec or fps change followed by F9 within the ring would otherwise
        // concat H.264 with HEVC.
        var settings = _settings.Current;
        var keyframes = KeyframePolicy.Effective(settings.ReplayBuffer);
        string capturePath = videoArgs != null
            ? "wgc"
            : FFmpegCommandBuilder.UsesAmfNativeCapture(settings, rawInput: false, plan.Source.AmfIndex) ? "amf" : "dda";
        _capturePath = capturePath;
        Logger.Info(CaptureSourceRules.LogLine(
            settings.Capture.Mode == CaptureMode.Monitor ? MonitorRef.FromProfile(settings.Capture) : null,
            plan.Source, topology, capturePath));
        // A monitor is keyed by its identity, not its DXGI output: a new primary renumbers the outputs, the footage stays the same.
        // Its size only counts for Native: a preset encodes every mode of the monitor at the same size (R4).
        string source = _wgc != null && videoArgs != null
            ? SegmentIdentity.SourceKey(true, plan.Hwnd, _wgc.Width, _wgc.Height, plan.Source.DisplayKey, settings.Video.Resolution)
            : SegmentIdentity.SourceKey(false, IntPtr.Zero, plan.Source.Width, plan.Source.Height, plan.Source.DisplayKey,
                                        settings.Video.Resolution);
        string stream = SegmentIdentity.StreamKey(settings.Video.Codec, settings.Video.Framerate,
            settings.Video.Resolution, audioArgs?.Count ?? 0, capturePath, keyframes);
        var identity = new SegmentIdentity(source, stream);
        int ownGeneration = _generation;
        _generations[ownGeneration] = new GenerationInfo(ownGeneration, identity,
            plan.TargetProcess ?? plan.Source.Label, DateTime.UtcNow, null);
        _currentIdentity = identity;
        _epoch = new BufferEpoch(ring, identity, ownGeneration, _bufferDir, memoryMode ? _memory : null);

        var args = FFmpegCommandBuilder.Build(settings, _segmentPattern,
            segmentOutput: true, segmentDurationSec: segSec, segmentWrap: 0,
            audioPipeArgs: audioArgs, source: plan.Source,
            videoInputArgs: videoArgs, keyframes: keyframes, mpegTsPipe: memoryMode);
        Logger.Info("[buffer-ffmpeg] CMD: " + args);

        if (memoryMode)
        {
            // Segments older than what a save can reach (plus slack) leave the RAM ring as soon as new ones arrive.
            _memory!.SetAgeLimit(TimeSpan.FromSeconds(SegmentRetention.AgeWindowSeconds(ring, CurrentRingPlan())));
        }
        else
        {
            // ffmpeg cannot (re)create a hidden file: names of this generation left over from an earlier run become visible.
            SegmentVisibility.ShowGeneration(_bufferDir, ownGeneration);
        }
        // Empty in RAM mode, the hidden ring in disk mode: nothing to look at in Explorer either way - if the folder is ours.
        if (_folderProblem is null) SegmentVisibility.UpdateFolder(_bufferDir, IsOurFolder(_bufferDir));

        _ffmpeg = FFmpegService.ForRecording(settings.Video.Codec);
        if (!_ffmpeg.IsAvailable())
        {
            BufferError?.Invoke(this, "ffmpeg.exe not found");
            _audio?.Dispose();
            _audio = null;
            _videoPipe?.Dispose();
            _videoPipe = null;
            _wgc?.Dispose();
            _wgc = null;
            return;
        }
        // Capture LOCAL references so this handler only reacts to ITS OWN
        // ffmpeg/audio/wgc instances (an old ffmpeg dying after a restart must
        // not dispose the brand-new pipeline or fire a false error).
        var ownFfmpeg = _ffmpeg;
        // Why a run ended is in its last lines: an unexpected exit searches them for ddagrab's mode-change errors.
        var stderrTail = new StderrTail(DisplayRestartPolicy.StderrLines);
        int videoLost = 0;
        _ffmpeg.StdErrLine += (_, line) =>
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            Logger.Info("[buffer-ffmpeg] " + line);
            stderrTail.Add(line);
            // ddagrab died mid-run (mode switch, monitor woke up): ffmpeg keeps going on the audio input and the ring stops
            // turning until the stall watchdog notices 30-50 s later. Ending the run now hands its exit - with the error in
            // stderr - to the display auto-restart (R2).
            if (DisplayRestartPolicy.IsVideoInputLost(line) && Interlocked.Exchange(ref videoLost, 1) == 0
                && !ownFfmpeg.StopRequested)
            {
                Logger.Warn("ReplayBuffer: the video input ended while ffmpeg keeps running - ending the run so it restarts");
                _ = ownFfmpeg.QuitAsync(DisplayRestartPolicy.QuitTimeout);
            }
        };
        var ownAudio = _audio;
        var ownWgc = _wgc;
        var ownVideoPipe = _videoPipe;
        void ReleaseRun()
        {
            BufferStateChanged?.Invoke(this, false);
            if (_audio == ownAudio)
            {
                ownAudio?.Dispose();
                _audio = null;
            }
            if (_videoPipe == ownVideoPipe)
            {
                ownVideoPipe?.Dispose();
                _videoPipe = null;
            }
            if (_wgc == ownWgc)
            {
                ownWgc?.Dispose();
                _wgc = null;
            }
        }
        _ffmpeg.Exited += (_, code) =>
        {
            if (_ffmpeg != ownFfmpeg) return;

            // Any exit we did NOT request is unexpected, regardless of the exit
            // code (0/255 self-exit means the pipeline died): a display mode change
            // restarts the buffer by itself, everything else is reported. Only a
            // StopRequested exit (our own graceful/forced stop) is silent.
            if (ownFfmpeg.StopRequested)
            {
                ReleaseRun();
                return;
            }
            OnRunEndedUnexpectedly(code, ownGeneration, () =>
            {
                ReleaseRun();
                // Genuine crash: drop the dead instance so IsRunning is accurate
                // and the process handle isn't held until GC. (Re-check we're
                // still the current instance to avoid nulling a fresh restart.)
                if (_ffmpeg == ownFfmpeg) _ffmpeg = null;
                // The pipe may still hold the last lines when the process is already gone.
                ownFfmpeg.WaitForStdErrEnd(TimeSpan.FromMilliseconds(500));
            }, () => stderrTail.Text);
        };

        try
        {
            _ffmpeg.Start(args);
            if (memoryMode)
            {
                // At once: ffmpeg blocks as soon as the stdout pipe is full.
                // A reader that fails keeps draining the pipe (ffmpeg must not block) and the run is restarted - instead
                // of ffmpeg hanging on a full stdout until the stall watchdog notices it 20-50 s later.
                // A run ended because its picture died finished cleanly on "q": its open segment is kept like on a stop.
                var feed = new MemoryBufferFeed(_ffmpeg.StandardOutputStream!, _memory!.OpenWriter(ownGeneration), segSec,
                    KeyframePolicy.SegmentTimeDelta(settings.Video.Framerate, keyframes),
                    () => ownFfmpeg.StopRequested || Volatile.Read(ref videoLost) == 1,
                    cause =>
                    {
                        if (_ffmpeg != ownFfmpeg) return;
                        Logger.Warn($"ReplayBuffer: RAM reader of generation {ownGeneration} failed ({cause}) - restarting the buffer");
                        RequestRestart();
                    });
                _memoryFeed = feed;
                feed.Start();
            }
            _genStartedUtc = DateTime.UtcNow;
            if (_generations.TryGetValue(ownGeneration, out var started))
                _generations[ownGeneration] = started with { StartedUtc = _genStartedUtc };
            _rateWatch = FrameRateWatch.For(capturePath, settings.Video.Framerate, _genStartedUtc);
            BufferStateChanged?.Invoke(this, true);
            StartWatchdog();
        }
        catch (Exception ex)
        {
            BufferError?.Invoke(this, ex.Message);
        }

        // Only now: the prune rules need the new generation registered and the running ring set.
        PruneOldSegments();
    }

    private static string FullDiskMessage(string drive)
        => L.T($"Speicher auf {drive} fast voll — Buffer gestoppt, damit Windows nicht vollläuft. Platz schaffen und Buffer wieder einschalten (Strg+F10).",
               $"Drive {drive} is almost full — buffer stopped so Windows does not run out of space. Free some space and turn the buffer back on (Ctrl+F10).");

    /// <summary>
    /// Whether the drive under the disk ring is so full that this explains an ffmpeg that ended or hangs. Never for a ring in
    /// RAM: it writes nothing there, so a restart helps and "drive full" would be the wrong advice. The epoch still is the
    /// ended run's here - only the next start replaces it.
    /// </summary>
    internal bool DiskRingDriveFull(out long freeBytes, out string drive)
    {
        freeBytes = 0;
        drive = "";
        return _epoch?.Memory is null
            && ProbeFreeSpace(_bufferDir, out freeBytes, out drive, out _) && freeBytes < DiskPlan.CriticalBytes;
    }

    private void MarkGenerationStopped(int generation)
    {
        if (_generations.TryGetValue(generation, out var info) && info.StoppedUtc is null)
            _generations.TryUpdate(generation, info with { StoppedUtc = DateTime.UtcNow }, info);
    }

    private DisplayTopology TopologyNow() => (Topology ?? DisplayTopologyCache.Shared).Get();

    /// <summary>
    /// Announces a fallback that starts, changes or ends with <paramref name="plan"/> (decision 4): log with the topology,
    /// then <see cref="CaptureNotice"/>. Assumes _lifecycleLock is held.
    /// </summary>
    private void AnnounceNotice(CaptureTargetResolver.CapturePlan plan, DisplayTopology topology)
    {
        if (_notices.Next(plan) is not { } notice) return;
        Logger.Warn($"Capture monitor: {notice.Message}{Environment.NewLine}{topology.Dump()}");
        try { CaptureNotice?.Invoke(this, notice); }
        catch (Exception ex) { Logger.Warn("CaptureNotice handler threw: " + ex.Message); }
    }

    /// <summary>
    /// The exit handler's part for an ffmpeg exit nobody asked for: <paramref name="release"/> lets the run go and awaits its
    /// last stderr lines (up to 500 ms), then <see cref="OnUnexpectedExit"/> decides. All along the buffer counts as coming
    /// back (<see cref="AutoRestartPending"/>), so a Ctrl+F9 in this window pauses it instead of a restart starting next to
    /// the recording.
    /// </summary>
    internal UnexpectedExitAction OnRunEndedUnexpectedly(int code, int generation, Action release, Func<string?> recentStderr)
    {
        _exitPending = true;
        try
        {
            release();
            return OnUnexpectedExit(code, recentStderr(), generation);
        }
        finally { _exitPending = false; }
    }

    /// <summary>
    /// The buffer's ffmpeg of <paramref name="generation"/> ended without being asked to. A full drive is reported as such.
    /// An exit the display explains (R2: a mode-change error in <paramref name="recentStderr"/>, or a display change just
    /// before) brings the buffer back by itself: one warm restart once the display settled, at most
    /// <see cref="DisplayRestartPolicy.MaxRestarts"/> per <see cref="DisplayRestartPolicy.RestartWindow"/> (R8). Anything
    /// else - and an exit beyond that bound - gets the "stopped unexpectedly" toast as before; beyond the bound the buffer
    /// still waits for the display (the next settled display change starts it, <see cref="RequestRevive"/>). A run that is
    /// over for good no longer shows as <see cref="CurrentPlan"/>.
    /// </summary>
    internal UnexpectedExitAction OnUnexpectedExit(int code, string? recentStderr, int generation)
    {
        MarkGenerationStopped(generation);
        // A full drive is the one crash with an obvious cause the user can fix.
        if (DiskRingDriveFull(out _, out string driveNow))
        {
            ForgetDeadRun(generation);
            BufferError?.Invoke(this, FullDiskMessage(driveNow));
            return UnexpectedExitAction.FullDisk;
        }

        var now = DateTime.UtcNow;
        var lastChange = LastDisplayChangeUtc?.Invoke();
        // The lock screen, a UAC prompt or a screen saver has the desktop: nothing can be captured until the user is back,
        // and the restart waits for exactly that - so it cannot loop and is not counted against the bound (R8). Several UAC
        // prompts in a minute must not use the bound up and leave the buffer off.
        if (!InputDesktopAvailable())
        {
            Logger.Info("ReplayBuffer: ffmpeg ended while another desktop has the input (lock screen / UAC / screen saver) " +
                        "- restarting once the desktop is back");
            _autoRestartPending = true;
            RequestWork(fullRestart: false, autoRestart: true);
            return UnexpectedExitAction.AutoRestart;
        }
        if (_autoRestarts.TryTake(recentStderr, lastChange, now, out int attempt))
        {
            Logger.Info($"ReplayBuffer: auto-restart after display change ({attempt}/{DisplayRestartPolicy.MaxRestarts})");
            _autoRestartPending = true;
            RequestWork(fullRestart: false, autoRestart: true);
            return UnexpectedExitAction.AutoRestart;
        }

        ForgetDeadRun(generation);
        if (DisplayRestartPolicy.IsDisplayCaused(recentStderr, lastChange, now))
        {
            Logger.Warn($"ReplayBuffer: ffmpeg ended after a display change, but {DisplayRestartPolicy.MaxRestarts} automatic restarts " +
                        $"within {DisplayRestartPolicy.RestartWindow.TotalSeconds:0} s already - not restarting again until the display changes");
            _waitingForDisplay = true;
        }
        BufferError?.Invoke(this, L.T($"Buffer unerwartet beendet (ffmpeg code {code}) — schau ins Log.",
                                      $"Buffer stopped unexpectedly (ffmpeg code {code}) — check the log."));
        return UnexpectedExitAction.Report;
    }

    /// <summary>
    /// The run of <paramref name="generation"/> is over for good: the views must not keep showing its plan as recorded.
    /// Left alone when a newer run has started meanwhile.
    /// </summary>
    private void ForgetDeadRun(int generation)
    {
        if (Volatile.Read(ref _generation) == generation && _ffmpeg is null) CurrentPlan = null;
    }

    // ---- buffer folder change ----

    /// <summary>
    /// A different buffer folder than before starts fresh: the own files of the NEW folder are removed (never while a
    /// save runs - the retention rules do it afterwards) and the OLD folder's segments are deleted in the background
    /// once no save can still be reading them. "Before" is the folder of the previous start in this process; the
    /// HKCU record (the folder of an earlier run) is trusted only at the first start of the process - if writing it
    /// kept failing, every warm restart would otherwise look like a move and empty the folder in use. Old folders
    /// whose cleanup never finished (app closed, save outlasted the wait) are listed in the record and retried at
    /// the first start of the next run.
    /// </summary>
    private bool HandleBufferFolderChange()
    {
        bool first = !_recordChecked;
        _recordChecked = true;

        var left = new List<string>();   // folders the buffer has moved away from
        if (first)
        {
            var recorded = _record.Read();
            if (BufferFolderRules.IsDifferentFolder(recorded, _bufferDir)) left.Add(recorded!);
        }
        if (!string.IsNullOrEmpty(_lastBufferDir) && BufferFolderRules.IsDifferentFolder(_lastBufferDir, _bufferDir)
            && !left.Any(o => !BufferFolderRules.IsDifferentFolder(o, _lastBufferDir)))
            left.Add(_lastBufferDir);

        var cleanup = new List<string>(left);
        if (first)
        {
            foreach (var pending in _record.ReadPending())
                if (BufferFolderRules.IsDifferentFolder(pending, _bufferDir)
                    && !cleanup.Any(o => !BufferFolderRules.IsDifferentFolder(o, pending)))
                    cleanup.Add(pending);
                else if (!BufferFolderRules.IsDifferentFolder(pending, _bufferDir))
                    _record.RemovePending(pending);   // the folder is in use again: nothing to clean
        }

        _lastBufferDir = _bufferDir;
        _record.Write(_bufferDir);

        // A folder the buffer leaves is no longer kept out of sight.
        foreach (var folder in left)
            if (IsOurFolder(folder)) SegmentVisibility.ShowFolder(folder);

        foreach (var folder in cleanup)
        {
            if (!IsOurFolder(folder) || !SafeCacheLocation(folder))
            {
                _record.RemovePending(folder);
                continue;
            }
            _record.AddPending(folder);   // before the work: it survives a closed app
            ScheduleOldFolderCleanup(folder);
        }
        if (left.Count == 0) return false;

        lock (_diskFilesGate)
        {
            if (_saving == 0)
            {
                int cleared = ClearBufferDir(_bufferDir);
                Logger.Info($"ReplayBuffer: buffer folder is now '{_bufferDir}' (was '{string.Join("', '", left)}') - starting fresh, removed {cleared} old file(s) from the new folder");
            }
        }
        return true;
    }

    private void ScheduleOldFolderCleanup(string oldDir)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var ct = _disposeCts.Token;
                // A save still reading from the old folder must finish first, however long a 30-minute clip takes on a
                // slow disk - giving up after a fixed time would leave gigabytes behind that nothing knows about.
                int n;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    lock (_diskFilesGate)
                    {
                        if (!BufferFolderRules.IsDifferentFolder(oldDir, _bufferDir))
                        {
                            _record.RemovePending(oldDir);
                            return;
                        }
                        if (_saving == 0)
                        {
                            n = ClearBufferDir(oldDir);
                            break;
                        }
                    }
                    await Task.Delay(500, ct).ConfigureAwait(false);
                }
                if (BufferFolderRules.HasOwnFiles(oldDir))
                {
                    Logger.Warn($"ReplayBuffer: the old buffer folder '{oldDir}' still holds files that could not be deleted ({n} removed) - tried again at the next start");
                    return;   // stays listed as pending
                }
                _record.RemovePending(oldDir);
                Logger.Info($"ReplayBuffer: emptied the old buffer folder '{oldDir}' ({n} file(s))");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Logger.Warn("Old buffer folder cleanup failed: " + ex.Message); }
        });
    }
    // ---- disk planning ----

    /// <summary>The newest complete segments of matching generations, ascending, as (bytes, end time).</summary>
    private List<(long Bytes, DateTime EndUtc)> RecentSamples(Func<GenerationInfo, bool> match, int max)
    {
        try
        {
            return SegmentFiles(_bufferDir, _generation).Complete
                .Where(f => f.File.LastWriteTimeUtc >= _sessionStartUtc
                            && _generations.TryGetValue(f.Generation, out var info) && match(info))
                .TakeLast(max).Select(f => (f.File.Length, f.File.LastWriteTimeUtc)).ToList();
        }
        catch { return new List<(long, DateTime)>(); }
    }

    private DiskForecast BuildForecast(string dir, int durationSeconds, int segSec, CaptureSource? source, long? observedBps)
    {
        long videoBps = FFmpegCommandBuilder.EffectiveBitrate(_settings.Current, source);
        long segBytes = DiskPlan.SegmentBytes(DiskPlan.EstimateSegmentBytes(segSec, videoBps), observedBps, segSec);
        long required = DiskPlan.RequiredBytes(durationSeconds, segSec, segBytes);
        if (!ProbeFreeSpace(dir, out long free, out string drive, out string volume))
            return new DiskForecast(durationSeconds, required, 0, "", false,
                new DiskDecision(0, false, true, required, 0));

        // Our own segments on this volume are freed again when pruned - they count as usable.
        if (!TryReclaimableBytes(dir, volume, out long occupied))
            return new DiskForecast(durationSeconds, required, free, drive, false, new DiskDecision(0, false, true, required, 0));
        var rb = _settings.Current.ReplayBuffer;
        long usable = DiskPlan.PlanningRoom(free - ReservedOutputBytes(volume), occupied, rb.MaxDiskMB, rb.MinimumFreeDiskMB);
        var decision = DiskPlan.Decide(durationSeconds, segSec, segBytes, usable);
        return new DiskForecast(durationSeconds, required, free, drive, true, decision,
            decision.Shortened || decision.CannotStart
                ? DiskPlan.LimitOf(free - ReservedOutputBytes(volume), occupied, rb.MaxDiskMB, rb.MinimumFreeDiskMB, drive) : null);
    }

    /// <summary>
    /// What a lookback of <paramref name="durationSeconds"/> would cost on the buffer drive, and what the buffer would
    /// do about it. No side effects - the settings page shows it next to the length picker.
    /// </summary>
    public DiskForecast Forecast(int durationSeconds)
    {
        var rb = _settings.Current.ReplayBuffer;
        string dir = string.IsNullOrEmpty(_bufferDir) ? ResolveBufferDir(warn: false) : _bufferDir;
        CaptureSource? source = CurrentPlan?.Source;
        if (source is null)
        {
            try { source = CaptureTargetResolver.Resolve(_settings.Current.Capture, _settings.Current, Topology).Source; }
            catch (InvalidOperationException) { }   // no monitor to capture: the estimate uses the WQHD base
        }
        return BuildForecast(dir, DurationText.Clamp(durationSeconds), Math.Max(1, rb.SegmentDurationSeconds), source, null);
    }

    /// <summary>
    /// Pre-start check: the configured lookback if it fits, a shorter one if not, none if even the shortest does not.
    /// Returns false when the buffer must not start.
    /// </summary>
    private bool DecideDiskPlan(CaptureTargetResolver.CapturePlan plan)
    {
        var s = _settings.Current;
        var rb = s.ReplayBuffer;
        int configured = RingLookbackSeconds;
        int seg = Math.Max(1, rb.SegmentDurationSeconds);

        // The previous generation's rate is the best guess for the next one - if it encoded the same way.
        // (Audio track count is not known yet, so only codec, fps and resolution are matched.)
        string prefix = $"{s.Video.Codec}|{s.Video.Framerate}|{s.Video.Resolution}|";
        var observed = DiskPlan.ObservedBytesPerSecond(RecentSamples(
            g => g.Identity.Stream.StartsWith(prefix, StringComparison.Ordinal), 12));

        var f = BuildForecast(_bufferDir, configured, seg, plan.Source, observed);
        _diskRingBytes = TryOwnedCacheBytes(_bufferDir, out long usedBytes) ? usedBytes : 0;
        if (!f.Known)
        {
            BufferError?.Invoke(this, L.T("Puffergröße oder freier Speicher unbekannt. Der Festplattenpuffer kann nicht starten.",
                                         "Cache size or free space is unknown. The disk buffer cannot start."));
            return false;
        }

        var d = f.Decision;
        if (d.CannotStart)
        {
            _diskCapSeconds = 0;
            _diskLimited = false;
            _diskCause = null;
            _stopCause = f.Limit;
            Logger.Warn($"ReplayBuffer: not starting - {DiskPlan.FormatBytes(f.FreeBytes)} free on {f.Drive}, even {DurationText.Format(DurationText.MinSeconds)} needs more");
            BufferError?.Invoke(this, L.T(
                $"Cachelimit oder freie Speicherreserve auf {f.Drive} reicht für den Festplattenpuffer nicht.",
                $"Cache limit or free-space reserve on {f.Drive} cannot accommodate the disk buffer."));
            return false;
        }

        _diskCapSeconds = d.EffectiveSeconds;
        _diskLimited = d.Shortened;
        _diskCause = f.Limit;
        if (d.Shortened)
        {
            if (d.EffectiveSeconds != _lastAnnouncedCap)
            {
                _lastAnnouncedCap = d.EffectiveSeconds;
                BufferInfo?.Invoke(this, L.T(
                    $"Cachelimit und Speicherreserve erlauben {DurationText.Format(d.EffectiveSeconds)} von {DurationText.Format(configured)} Rückblick auf {f.Drive}.",
                    $"Cache limit and free-space reserve allow {DurationText.Format(d.EffectiveSeconds)} of the requested {DurationText.Format(configured)} lookback on {f.Drive}."));
            }
        }
        else
        {
            _lastAnnouncedCap = -1;
        }
        return true;
    }

    /// <summary>The default buffer folder or one this app created: only such a folder is ever hidden.</summary>
    private bool IsOurFolder(string dir)
        => !string.IsNullOrWhiteSpace(dir)
           && (!BufferFolderRules.IsDifferentFolder(dir, SettingsService.ExpandPath(PathRules.DefaultBufferFolder))
               || _record.WasCreated(dir));

    /// <summary>
    /// What our own segments hold on <paramref name="volume"/> - the buffer folder there and old folders still waiting to be
    /// emptied. An old folder on another drive gives nothing back here.
    /// </summary>
    private bool TryReclaimableBytes(string currentDirectory, string volume, out long bytes)
        => TryOwnedCacheBytes(currentDirectory, out bytes, allowMissing: true, onlyVolume: volume);

    private bool TryOwnedCacheBytes(string currentDirectory, out long bytes, bool allowMissing = false, string? onlyVolume = null)
    {
        if (!DiskProbe.TryCacheBytes(currentDirectory, out bytes, allowMissing)) return false;
        foreach (var oldDir in _record.ReadPending())
        {
            if (!BufferFolderRules.IsDifferentFolder(oldDir, currentDirectory) ||
                !IsOurFolder(oldDir) || !SafeCacheLocation(oldDir)) continue;
            if (onlyVolume is not null && !(ProbeFreeSpace(oldDir, out _, out _, out string oldVolume)
                && string.Equals(oldVolume, onlyVolume, StringComparison.OrdinalIgnoreCase))) continue;
            if (!DiskProbe.TryCacheBytes(oldDir, out long oldBytes, allowMissing: true)) return false;
            if (oldBytes > long.MaxValue - bytes) return false;
            bytes += oldBytes;
        }
        return true;
    }

    // ---- RAM or disk ----

    /// <summary>Audio tracks the run will most likely have (as AudioTrackSet splits them), for the size estimate.</summary>
    private static int ExpectedAudioTracks(AppSettings s)
    {
        bool mic = s.Audio.RecordMicrophone && !string.IsNullOrWhiteSpace(s.Audio.MicDeviceId);
        bool sys = s.Audio.RecordSystemSound;
        return mic && sys && s.Audio.SeparateMicTrack ? 2 : (mic || sys ? 1 : 0);
    }

    /// <summary>
    /// The storage a lookback of <paramref name="durationSeconds"/> would use with the current settings and free RAM.
    /// No side effects - the settings page shows it next to the length picker.
    /// </summary>
    public StorageDecision PlanStorage(int durationSeconds)
    {
        var (ram, budget, recentLowMemory) = StorageInputs(coldStart: _memory is null);
        return ChooseStorage(durationSeconds, budget, ram, recentLowMemory, out _);
    }

    /// <summary>
    /// <see cref="BufferStoragePlanner.Decide"/> with the current settings; when Automatic lands on a drive that cannot hold
    /// the whole length, the storage that holds more (<see cref="BufferStoragePlanner.LongerOf"/>).
    /// </summary>
    /// <param name="drive">The buffer drive when it was looked at, otherwise empty.</param>
    private StorageDecision ChooseStorage(int lookback, long budget, RamStatus? ram, bool recentLowMemory, out string drive)
    {
        var s = _settings.Current;
        var rb = s.ReplayBuffer;
        drive = "";
        var d = Decide(rb.StorageMode);
        if (rb.StorageMode != BufferStorageMode.Auto || d.Kind != BufferStorageKind.Disk
            || d.Reason == StorageReason.CodecUnsupported) return d;
        var forecast = Forecast(lookback);
        drive = forecast.Drive;
        int diskSeconds = _folderProblem is null && forecast.Known ? forecast.Decision.EffectiveSeconds : 0;
        return BufferStoragePlanner.LongerOf(d, diskSeconds, Decide(BufferStorageMode.Memory));

        StorageDecision Decide(BufferStorageMode mode)
            => BufferStoragePlanner.Decide(mode, MpegTs.SupportsCodec(s.Video.Codec), lookback, Math.Max(1, rb.SegmentDurationSeconds),
                FFmpegCommandBuilder.MaxEffectiveBitrate(s), ExpectedAudioTracks(s), budget, ram, recentLowMemory);
    }

    /// <summary>
    /// The longest lookback Auto keeps in RAM with the current settings and RAM state (0 = always disk) - the settings page
    /// shows this instead of a fixed "about 5 minutes".
    /// </summary>
    public int LongestMemoryLookback()
    {
        var s = _settings.Current;
        var (ram, budget, recentLowMemory) = StorageInputs(coldStart: _memory is null);
        return BufferStoragePlanner.LongestAutoMemoryLookback(MpegTs.SupportsCodec(s.Video.Codec),
            Math.Max(1, s.ReplayBuffer.SegmentDurationSeconds), FFmpegCommandBuilder.MaxEffectiveBitrate(s),
            ExpectedAudioTracks(s), budget, ram, recentLowMemory);
    }

    /// <summary>
    /// RAM state, RAM budget and low-RAM history for a storage decision. Our own ring counts as available: it is ours to
    /// give back, and leaving it out made a warm restart see its own 1.2 GB as "the game's" and shrink or drop the ring.
    /// The history only matters at a cold start.
    /// </summary>
    private (RamStatus? Ram, long Budget, bool RecentLowMemory) StorageInputs(bool coldStart)
    {
        var rb = _settings.Current.ReplayBuffer;
        var measured = ReadRam();
        var ram = BufferStoragePlanner.WithOwnRing(measured, _memory?.BytesInUse ?? 0);
        long budget = (long)BufferStoragePlanner.EffectiveMaxMemoryMB(rb.MaxMemoryMB, ram?.TotalBytes ?? 0) << 20;
        bool recent = coldStart && rb.StorageMode == BufferStorageMode.Auto
                      && _record.ReadLowMemory() is { } t
                      && DateTime.UtcNow - t < BufferStoragePlanner.RecentLowMemoryWindow;
        return (ram, budget, recent);
    }

    /// <summary>Forgets that the RAM ring had to be shortened (the user changed the storage setting).</summary>
    public void ClearLowMemoryHistory() => _record.WriteLowMemory(null);

    /// <summary>
    /// RAM or disk for the next run. A cold start or changed settings decide anew. A warm restart with the same settings
    /// (Alt-Tab, window resize, a manual recording) keeps the previous decision AS IT IS: never a shorter RAM ring, never a
    /// switch from RAM to disk - that would throw the lookback away, and memory pressure is the low-RAM guard's job
    /// (<see cref="GuardMemory"/>). The one exception: a RAM ring that is short because the disk was too small, once the user
    /// changed the disk limits or picked another folder - the settings page promises that this helps. Switching stores starts
    /// a fresh lookback: RAM segments and mp4 files are different containers and are never joined into one clip, so the old
    /// footage is released (RAM) or left to the prune (disk) - documented loss. Assumes _lifecycleLock is held.
    /// </summary>
    private StorageDecision DecideStorage(bool coldStart)
    {
        var s = _settings.Current;
        var rb = s.ReplayBuffer;
        int seg = Math.Max(1, rb.SegmentDurationSeconds);
        int lookback = RingLookbackSeconds;
        long video = FFmpegCommandBuilder.MaxEffectiveBitrate(s);
        int tracks = ExpectedAudioTracks(s);
        string key = string.Join("|", rb.StorageMode, rb.MaxMemoryMB, lookback, seg, s.Video.Codec, video, tracks);

        // StartCore has just resolved the folder. Taken over even when the decision stays: a change is answered now or never,
        // not by a switch at some later Alt-Tab.
        var disk = (rb.MaxDiskMB, rb.MinimumFreeDiskMB, _bufferDir);
        bool diskChanged = _storageDisk != disk;
        _storageDisk = disk;

        var previous = _storage;
        bool shortForTheDisk = previous?.Reason == StorageReason.DiskTooSmall && _memoryLimited;
        bool keep = !coldStart && previous is not null && _storageKey == key
                    && (previous.Kind == BufferStorageKind.Disk || _memory is not null)
                    && !(shortForTheDisk && diskChanged);
        if (keep)
        {
            _storageKey = key;
            return previous!;
        }

        var (ram, budget, recentLowMemory) = StorageInputs(coldStart);
        var d = ChooseStorage(lookback, budget, ram, recentLowMemory, out string fullDrive);

        if (d.Reason == StorageReason.CodecUnsupported && rb.StorageMode != BufferStorageMode.Disk && !_codecFallbackLogged)
        {
            _codecFallbackLogged = true;
            Logger.Info($"ReplayBuffer: {s.Video.Codec} does not survive MPEG-TS - the ring stays on the disk for this codec");
        }
        if (d.Reason == StorageReason.RecentLowMemory && !_recentLowMemoryAnnounced)
        {
            _recentLowMemoryAnnounced = true;
            BufferInfo?.Invoke(this, L.T(
                "Beim letzten Mal war der Arbeitsspeicher knapp und der RAM-Rückblick musste gekürzt werden — der Buffer nutzt deshalb vorerst die Festplatte (versteckter Ordner). Ändern unter Video → Zwischenspeicher.",
                "Last time the RAM ran low and the in-memory lookback had to be shortened — the buffer uses the disk (hidden folder) for now. Change it under Video → Buffer storage."));
        }

        if (previous is not null && previous.Kind != d.Kind && !coldStart)
        {
            _sessionStartUtc = DateTime.UtcNow;
            Logger.Info($"ReplayBuffer: storage switches {previous.Kind} -> {d.Kind} - the lookback starts over");
        }

        if (d.Kind == BufferStorageKind.Memory)
        {
            if (_memory is null) _memory = new MemorySegmentStore(d.BudgetBytes);
            else _memory.SetBudget(d.BudgetBytes);
            _memoryCapSeconds = d.Shortened ? d.LookbackSeconds : 0;
            _memoryLimited = d.Shortened;
            // A budget below the RAM limit of the settings is what the free RAM left of it.
            _memoryCause = !d.Shortened ? null
                : d.BudgetBytes < budget ? new LimitCause(LookbackLimit.LowRam, ram?.AvailableBytes ?? 0)
                : new LimitCause(LookbackLimit.RamLimit, budget);
            _memoryCutUtc = DateTime.MinValue;
            _memoryCutGen2 = -1;
            _memoryGrowth.Reset();
            if (d.Shortened && d.Reason == StorageReason.DiskTooSmall)
            {
                if (!_diskCutAnnounced)
                {
                    _diskCutAnnounced = true;
                    string where = fullDrive.Length > 0 ? fullDrive : L.T("dem Pufferlaufwerk", "the buffer drive");
                    string why = _folderProblem ?? L.T($"Auf {where} ist zu wenig Platz für {DurationText.Format(lookback)} Rückblick.",
                                                       $"There is too little space on {where} for a {DurationText.Format(lookback)} lookback.");
                    BufferInfo?.Invoke(this, why + L.T(
                        $" Der Buffer nutzt deshalb den Arbeitsspeicher und hält {DurationText.Format(d.LookbackSeconds)}.",
                        $" The buffer uses the RAM instead and keeps {DurationText.Format(d.LookbackSeconds)}."));
                }
            }
            else if (d.Shortened && !_lowMemoryAnnounced)
            {
                _lowMemoryAnnounced = true;
                BufferInfo?.Invoke(this, L.T(
                    $"Zu wenig Arbeitsspeicher für {DurationText.Format(lookback)} Rückblick im RAM — Buffer läuft mit {DurationText.Format(d.LookbackSeconds)}. Für längere Rückblicke „Zwischenspeicher: Automatisch“ oder „Festplatte“ wählen.",
                    $"Not enough RAM for a {DurationText.Format(lookback)} lookback in memory — the buffer runs with {DurationText.Format(d.LookbackSeconds)}. For longer lookbacks choose storage “Automatic” or “Disk”."));
            }
        }
        else
        {
            ReleaseMemory();
        }

        Logger.Info($"ReplayBuffer: storage {d.Kind} ({d.Reason}), ring ~{DiskPlan.FormatBytes(d.EstimatedBytes)}" +
                    (d.Kind == BufferStorageKind.Memory ? $", RAM budget {DiskPlan.FormatBytes(d.BudgetBytes)}" : "") +
                    (ram is { } r ? $", free RAM (incl. own ring) {DiskPlan.FormatBytes(r.AvailableBytes)} of {DiskPlan.FormatBytes(r.TotalBytes)}" : ""));
        _storage = d;
        _storageKey = key;
        return d;
    }

    /// <summary>Gives the RAM ring back (pinned segments go when their save is done).</summary>
    private void ReleaseMemory()
    {
        var mem = _memory;
        _memory = null;
        _memoryCapSeconds = 0;
        _memoryLimited = false;
        _memoryCause = null;
        if (mem is null) return;
        bool held = mem.BytesInUse > 0;
        mem.Dispose();
        if (held) CollectFreedMemory();
    }

    /// <summary>
    /// Evicted blocks are large-object-heap arrays: dropped, they are garbage, and the OS sees no free RAM until a gen-2
    /// collection - a low-RAM guard measuring before that would cut again and again for nothing. One blocking collection
    /// right after the ring shrank makes the memory really free. Not compacting: the blocks are all the same size, and the
    /// freed regions are decommitted without moving anything.
    /// </summary>
    private static void CollectFreedMemory()
    {
        try { GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false); }
        catch (Exception ex) { Logger.Warn("GC after freeing the RAM ring failed: " + ex.Message); }
    }

    /// <summary>Lets the reader of the stopped ffmpeg finish its stream (the last segment), then drops it.</summary>
    private void DisposeMemoryFeed()
    {
        var feed = _memoryFeed;
        _memoryFeed = null;
        if (feed is null) return;
        if (!feed.WaitForEnd(TimeSpan.FromSeconds(3)))
            Logger.Warn("RAM buffer: the reader did not finish within 3 s");
        Logger.Info($"RAM buffer: generation {feed.Writer.Generation} read {feed.BytesRead / (1024 * 1024)} MiB, " +
                    $"{feed.Writer.Completed} segments ({feed.Writer.Dropped} dropped), reader CPU {feed.CpuTime.TotalSeconds:0.00} s");
        feed.Dispose();
    }

    /// <summary>
    /// The captured window is not what the run started with. A new size (F5 to fullscreen, a resolution change in the game's
    /// menu) or a closed window is everyday life: the buffer restarts on the new target, without a message and without a limit.
    /// Only a capture that broke counts as a failed source.
    /// </summary>
    private void WindowTargetLost(int generation, string reason, bool failed)
    {
        if (failed) SourceFailed(generation, reason);
        else if (generation == Volatile.Read(ref _generation)) RequestRestart();
    }

    /// <summary>
    /// The silent inputs of a run whose sound failed too often, one per track so its footage still joins the footage before;
    /// null for every other run. Taken once: the restart after this one tries the sound again.
    /// </summary>
    private IReadOnlyList<string>? TakeSilentAudio()
    {
        if (_soundOffReason is not { } reason) return null;
        _soundOffReason = null;
        AudioWarning = reason;
        return Enumerable.Repeat(FFmpegCommandBuilder.SilentAudioInput, Math.Max(1, _audioTracks)).ToList();
    }

    /// <summary>
    /// A source of the running capture failed: restart, at most three times a minute. Then the picture is given up - but a
    /// sound source never takes the picture with it, the buffer goes on silently.
    /// </summary>
    private void SourceFailed(int generation, string reason, bool audio = false)
    {
        _ = Task.Run(async () =>
        {
            await _lifecycleLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!_wantedOn || !IsRunning || generation != _generation || _faultedGeneration == generation) return;
                _faultedGeneration = generation;
                if ((audio ? _audioRecovery : _sourceRecovery).TryTake(Clock()))
                {
                    if (audio) _soundOffAnnounced = false;   // a new episode
                    BufferInfo?.Invoke(this, L.T($"Aufnahmequelle ausgefallen, Buffer startet neu: {reason}",
                                                $"Capture source failed, restarting buffer: {reason}"));
                    RequestRestart();
                }
                else if (audio)
                {
                    Logger.Warn($"ReplayBuffer: the sound failed again ({reason}) - going on without it until the next restart");
                    _soundOffReason = reason;
                    if (!_soundOffAnnounced)
                    {
                        _soundOffAnnounced = true;
                        BufferError?.Invoke(this, L.T(
                            $"Der Ton ist mehrmals ausgefallen ({reason}). Der Buffer nimmt ohne Ton weiter auf und versucht es beim nächsten Neustart des Buffers wieder.",
                            $"The sound failed several times ({reason}). The buffer keeps recording without sound and tries it again the next time it restarts."));
                    }
                    RequestRestart();
                }
                else
                {
                    _wantedOn = false;
                    await StopCoreAsync().ConfigureAwait(false);
                    BufferError?.Invoke(this, L.T($"Buffer nach wiederholten Aufnahmefehlern gestoppt: {reason}",
                                                 $"Buffer stopped after repeated capture errors: {reason}"));
                }
            }
            finally { _lifecycleLock.Release(); }
        });
    }

    public async Task StopAsync()
    {
        CancelDebounce();
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            // Off, or paused for a manual recording: a scheduled automatic restart or a display change must not bring it back.
            _wantedOn = false;
            _autoRestartPending = false;
            _waitingForDisplay = false;
            _stopCause = null;
            await StopCoreAsync().ConfigureAwait(false);
            // Off for real (not a pause for a manual recording): the RAM goes back now, the next start is a cold one anyway.
            if (!Suspended)
            {
                StopSuspendGuard();
                ReleaseMemory();
                _storage = null;
                _storageKey = null;
            }
        }
        finally { _lifecycleLock.Release(); }
    }

    // Assumes _lifecycleLock is held. Stops ffmpeg + audio + wgc; does NOT clear segments.
    private async Task StopCoreAsync()
    {
        _watchdogCts?.Cancel();
        if (_ffmpeg is not null)
            await _ffmpeg.StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        MarkGenerationStopped(_generation);
        // ffmpeg is gone: its reader drains the rest of the pipe and closes the last RAM segment.
        DisposeMemoryFeed();
        _ffmpeg?.Dispose();
        _ffmpeg = null;
        _audio?.Dispose();
        _audio = null;
        _videoPipe?.Dispose();
        _videoPipe = null;
        _wgc?.Dispose();
        _wgc = null;
        // _lastStartedSource stays: the StartCore of a warm restart compares with it.
        CurrentPlan = null;
        BufferStateChanged?.Invoke(this, false);
    }

    public async Task ToggleAsync()
    {
        // Coming back from a mode switch counts as on: a cold start now would throw the history away.
        if (IsRunning || AutoRestartPending)
        {
            await StopAsync().ConfigureAwait(false);
        }
        else
        {
            // Toggling ON is an explicit intent — honour it even if the auto-start
            // checkbox was off, instead of silently doing nothing (#19).
            if (!_settings.Current.ReplayBuffer.Enabled)
            {
                _settings.Current.ReplayBuffer.Enabled = true;
                _settings.Save();
            }
            await StartInternalAsync(clearHistory: true).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Coalesces settings-driven restart requests: many rapid calls (sliders,
    /// codec-list refresh) collapse into a single FULL restart ~300 ms after the
    /// last request, instead of a restart storm.
    /// </summary>
    public void RequestRestart() => RequestWork(fullRestart: true);

    /// <summary>
    /// Target changed (game started/stopped, foreground re-pin): debounced like
    /// RequestRestart, but if the video monitor is unchanged only the AUDIO
    /// source is swapped in place — zero video interruption, zero history loss.
    /// A pending full-restart request always escalates (never downgraded).
    /// </summary>
    public void RequestRetarget() => RequestWork(fullRestart: false);

    private bool _pendingFullRestart;
    // A display-caused exit asked to bring the buffer back (nothing runs, so a plain restart would do nothing).
    private bool _pendingAutoRestart;

    private void RequestWork(bool fullRestart, bool autoRestart = false)
    {
        lock (_debounceLock)
        {
            if (fullRestart) _pendingFullRestart = true;
            if (autoRestart) _pendingAutoRestart = true;
            // After a mode switch the display needs a moment to settle (R8): whatever is coalesced with the automatic
            // restart waits as long as it does - counted from the LAST display event, so a game flipping the mode again
            // during the wait pushes the restart back instead of getting one restart per flip.
            bool waitForDisplay = _pendingAutoRestart;
            var delay = waitForDisplay ? AutoRestartDelay : TimeSpan.FromMilliseconds(300);
            var maxWait = AutoRestartMaxWait;
            _restartDebounceCts?.Cancel();
            _restartDebounceCts?.Dispose();
            var cts = new CancellationTokenSource();
            _restartDebounceCts = cts;
            var token = cts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    if (waitForDisplay)
                    {
                        await DisplayRestartPolicy.WaitForQuietDisplayAsync(LastDisplayChangeUtc, delay, maxWait, token).ConfigureAwait(false);
                        // ACCESS_LOST also means the lock screen, Ctrl+Alt+Del or a UAC prompt took the desktop: a start now
                        // fails with "access denied" and nothing would bring the buffer back after it (no display event).
                        if (await DisplayRestartPolicy.WaitForInputDesktopAsync(InputDesktopAvailable, DisplayRestartPolicy.DesktopPollInterval,
                                () => Logger.Info("ReplayBuffer: another desktop has the input (lock screen / UAC / screen saver) - the restart waits for it"),
                                token).ConfigureAwait(false))
                        {
                            // Back on the desktop a game takes its fullscreen mode again, a monitor may still wake: settle once more.
                            Logger.Info("ReplayBuffer: the desktop is back - restarting once the display is quiet");
                            await DisplayRestartPolicy.WaitForQuietDisplayAsync(LastDisplayChangeUtc, delay, maxWait, token).ConfigureAwait(false);
                        }
                    }
                    else
                        await Task.Delay(delay, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return; }
                if (token.IsCancellationRequested) return;
                bool full, auto;
                lock (_debounceLock)
                {
                    full = _pendingFullRestart;
                    auto = _pendingAutoRestart;
                    _pendingFullRestart = false;
                    _pendingAutoRestart = false;
                }
                try
                {
                    if (auto) await AutoRestartAsync(settingsChanged: full).ConfigureAwait(false);
                    else if (full) await RestartIfRunningAsync().ConfigureAwait(false);
                    else await RetargetAsync().ConfigureAwait(false);
                }
                catch (Exception ex) { Logger.Error("Debounced buffer restart/retarget failed", ex); }
            });
        }
    }

    /// <summary>
    /// The automatic restart after a display-caused exit: starts the buffer again WARM (a new generation, the history
    /// kept), re-resolving the monitor at its new mode - unless it was switched off or paused for a recording meanwhile.
    /// </summary>
    /// <param name="settingsChanged">A settings restart was coalesced into this one.</param>
    private async Task AutoRestartAsync(bool settingsChanged)
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsRunning)
            {
                // Something started it meanwhile; only a coalesced settings change still needs the restart.
                if (!settingsChanged) return;
                Logger.Info("ReplayBuffer: restart triggered by settings change");
                await StopCoreAsync().ConfigureAwait(false);
                StartCore(clearHistory: false);
                return;
            }
            if (!_wantedOn || Suspended || !_settings.Current.ReplayBuffer.Enabled)
            {
                Logger.Info("ReplayBuffer: automatic restart dropped - the buffer was switched off or paused meanwhile");
                return;
            }
            StartCore(clearHistory: false);
        }
        finally
        {
            _autoRestartPending = false;
            _lifecycleLock.Release();
        }
    }

    /// <summary>
    /// The display settled after a change (the display watcher calls this after every burst): a buffer that is on but waits
    /// for a monitor (<see cref="WaitingForDisplay"/>) starts again, warm - the history kept. Otherwise nothing happens.
    /// </summary>
    public void RequestRevive()
    {
        if (!_waitingForDisplay) return;
        _ = ReviveAsync();
    }

    internal async Task ReviveAsync()
    {
        try
        {
            await _lifecycleLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (IsRunning || !_waitingForDisplay) return;
                if (!_wantedOn || Suspended || !_settings.Current.ReplayBuffer.Enabled)
                {
                    _waitingForDisplay = false;
                    return;
                }
                Logger.Info("ReplayBuffer: the display changed - starting the buffer again (it was on and waited for the display)");
                StartCore(clearHistory: false);
            }
            finally { _lifecycleLock.Release(); }
        }
        catch (Exception ex) { Logger.Error("Buffer start after a display change failed", ex); }
    }

    /// <summary>
    /// Re-resolves the capture plan. If only the audio target changed (same
    /// monitor) the audio source is swapped in place; otherwise falls back to a
    /// full warm restart (history-preserving) to move the video to the new monitor.
    /// </summary>
    public async Task RetargetAsync()
    {
        bool needFullRestart = false;
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!IsRunning) return;
            CaptureTargetResolver.CapturePlan plan;
            try
            {
                plan = CaptureTargetResolver.Resolve(_settings.Current.Capture, _settings.Current, Topology);
            }
            catch (InvalidOperationException ex)
            {
                // No monitor to move to: the running capture goes on as it is (if it dies, its exit is handled).
                Logger.Warn("ReplayBuffer: retarget skipped - " + ex.Message);
                return;
            }
            // "Video unchanged" = same source (monitor, DXGI output, size) AND, for WGC
            // window capture, the same window — a different hwnd needs a new video pipeline.
            bool videoUnchanged = CurrentPlan is { } prev && SessionRules.KeepsVideo(prev, plan);
            if (videoUnchanged && _audio != null)
            {
                if (_audio.SwapSystemSource(plan.SysMode, plan.AudioPid))
                {
                    CurrentPlan = plan;
                    AnnounceNotice(plan, TopologyNow());
                    Logger.Info($"ReplayBuffer: retargeted audio in place → video='{plan.VideoLabel}', audio='{plan.AudioLabel}' (kein Video-Neustart, Historie intakt)");
                    return;
                }
            }
            // Monitor changed, no audio pipe, or swap failed → full warm restart.
            needFullRestart = true;
        }
        finally { _lifecycleLock.Release(); }

        if (needFullRestart)
            await RestartIfRunningAsync().ConfigureAwait(false);
    }

    private void CancelDebounce()
    {
        lock (_debounceLock)
        {
            _restartDebounceCts?.Cancel();
            _restartDebounceCts?.Dispose();
            _restartDebounceCts = null;
            _pendingAutoRestart = false;
        }
    }

    /// <summary>
    /// Warm restart: stops and restarts ffmpeg to pick up new settings WITHOUT
    /// clearing the recorded segments (a new generation is written, old segments
    /// survive so a clip saved right after still has its history).
    /// </summary>
    public async Task RestartIfRunningAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!IsRunning) return;
            Logger.Info("ReplayBuffer: restart triggered by settings change");
            await StopCoreAsync().ConfigureAwait(false);
            StartCore(clearHistory: false);
        }
        finally { _lifecycleLock.Release(); }
    }

    /// <summary>
    /// Approximate seconds currently available to save (complete segments of the current identity inside the
    /// lookback window × segment length, capped at the effective lookback). For honest UI display.
    /// </summary>
    public int AvailableSeconds()
    {
        if (!IsRunning || string.IsNullOrEmpty(_bufferDir)) return 0;
        int segSec = Math.Max(1, _runningRing.SegmentSeconds);
        int target = EffectiveDurationSeconds;
        var cutoff = DateTime.UtcNow - TimeSpan.FromSeconds(target);
        var identity = _currentIdentity;   // read once: not once per file
        if (_epoch?.Memory is { } mem)
        {
            double seconds = mem.Snapshot()
                .Where(s => s.EndUtc >= _sessionStartUtc && s.EndUtc > cutoff && IsIdentity(s.Generation, identity))
                .Sum(s => s.Duration.TotalSeconds);
            return Math.Min(target, (int)seconds);
        }
        int complete;
        try
        {
            complete = SegmentFiles(_bufferDir, _generation).Complete
                .Count(f => f.File.LastWriteTimeUtc >= _sessionStartUtc
                            && f.File.LastWriteTimeUtc > cutoff
                            && IsIdentity(f.Generation, identity));
        }
        catch { return 0; }
        return Math.Min(target, complete * segSec);
    }

    private static string LocalClock(DateTime utc)
        => utc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    /// <param name="Pins">RAM mode: the picked segments, pinned until the save has copied them out.</param>
    private sealed record ClipScan(BufferMaterial Material, StitchPlan? Plan, MemoryPin? Pins = null);
    private sealed record GifScan(BufferMaterial Material, IReadOnlyList<SegmentCandidate> Pick, MemoryPin? Pins = null);

    /// <summary>
    /// Save the most recent N seconds into a single MP4. Concat demuxer + stream
    /// copy — no re-encoding, instant for short clips, tens of seconds for 30 minutes.
    /// Reentrancy-guarded and stall-bounded (see <see cref="ConcatWatch"/>).
    /// </summary>
    public Task<string?> SaveLastAsync() => SaveLastAsync(null);

    private const long SaveWriteMargin = 4L << 20;

    private bool TryClaimSave()
    {
        lock (_diskFilesGate)
        {
            if (_saving != 0) return false;
            Volatile.Write(ref _saving, 1);
            return true;
        }
    }

    private void SetDiskPins(IEnumerable<SegmentCandidate> segments)
    {
        lock (_diskFilesGate)
            _diskPins = segments.Where(s => s.Memory is null).Select(s => s.Path)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private void ReleaseSave()
    {
        lock (_diskFilesGate)
        {
            Volatile.Write(ref _saveReservation, null);
            _diskPins = null;
            Volatile.Write(ref _saving, 0);
        }
    }

    private long ReservedOutputBytes(string volume)
    {
        var reservation = Volatile.Read(ref _saveReservation);
        return reservation is not null && string.Equals(reservation.Volume, volume, StringComparison.OrdinalIgnoreCase)
            ? reservation.RemainingBytes : 0;
    }

    private bool TryReserveOutput(BufferEpoch epoch, string outputDirectory, string partPath, string? intermediate,
        long workspace, long maxGifBytes, out long gifLimit)
    {
        gifLimit = 0;
        if (!DiskProbe.TryGetFreeSpace(outputDirectory, out long outputFree, out _, out string outputVolume)) return false;
        string cacheDirectory = _bufferDir;
        long allowance = outputFree;
        if (epoch.Memory is null || IsRunning && _epoch?.Memory is null)
        {
            if (!DiskProbe.TryGetFreeSpace(cacheDirectory, out long cacheFree, out _, out string cacheVolume)) return false;
            var rb = _settings.Current.ReplayBuffer;
            long writerHeadroom = WriterHeadroom(Math.Max(1, _runningRing.SegmentSeconds));
            allowance = DiskPlan.OutputWriteAllowance(
                string.Equals(outputVolume, cacheVolume, StringComparison.OrdinalIgnoreCase),
                cacheFree, outputFree, rb.MinimumFreeDiskMB, writerHeadroom);
        }
        if (maxGifBytes > 0)
        {
            gifLimit = Math.Min(maxGifBytes, (allowance - workspace) / 2);
            if (gifLimit <= SaveWriteMargin) return false;
            workspace += 2 * gifLimit;
        }
        if (allowance < workspace) return false;
        Volatile.Write(ref _saveReservation, new SaveReservation(outputVolume, workspace, partPath, intermediate));
        return true;
    }

    private void ReportSaveSpaceFailure(SaveKind kind)
    {
        BufferError?.Invoke(this, L.T("Nicht genug messbarer Speicher für die Ausgabe und ihre Arbeitsdateien.",
                                     "Not enough measurable space for the output and its working files."));
        SignalFailed(kind, SaveFailureReason.NoDiskSpace);
    }

    public async Task<string?> SaveLastAsync(int? durationSeconds)
    {
        // Reentrancy guard: a second F9 while a save is in flight must not kill
        // the running concat (which would corrupt the first clip).
        if (!TryClaimSave())
        {
            BufferInfo?.Invoke(this, ClipSavePolicy.BusyMessage(_currentSave, SaveKind.Clip));
            SignalFailed(SaveKind.Clip, SaveFailureReason.Busy);
            return null;
        }
        string? listPath = null;
        string? chaptersPath = null;
        MemoryPin? pins = null;
        var temps = new List<string>();
        try
        {
            // One snapshot of the running recording - ring, identity, generation, folder - for the whole save. A warm
            // restart during the scan (Alt-Tab in Auto mode) must not change the answer halfway.
            var epoch = _epoch;
            if (!IsRunning || epoch is null)
            {
                BufferInfo?.Invoke(this, L.T("Buffer läuft gerade nicht (evtl. Neustart) — gleich nochmal probieren.",
                                             "Buffer isn't running right now (possibly restarting) — try again in a moment."));
                SignalFailed(SaveKind.Clip, SaveFailureReason.NotRunning);
                return null;
            }
            bool fromMemory = epoch.Memory is not null;

            // Sized from the RUNNING ring: a duration raised a moment ago (restart still pending)
            // must not make this save reach into the overwrite reserve of the old, smaller ring.
            // The game's own F9 length (or the standard one) is read here, on the pressing thread, and capped by the ring.
            int capacity = Math.Min(EffectiveDurationSeconds, epoch.Ring.PickCount * epoch.Ring.SegmentSeconds);
            int requested;
            if (durationSeconds is int explicitSeconds)
            {
                requested = Math.Clamp(explicitSeconds, 1, Math.Max(1, capacity));
                if (explicitSeconds > requested)
                    BufferInfo?.Invoke(this, L.T($"Der laufende Buffer bietet bis zu {requested} s Rückblick.",
                                                 $"The running buffer offers up to {requested} s of footage."));
            }
            else
            {
                var pressClip = ResolvePressClip();
                requested = Math.Min(capacity, pressClip.Seconds);
                Logger.Info("SaveLast: " + PressClipLength.Describe(pressClip));
            }
            var nowUtc = DateTime.UtcNow;
            // What is on screen NOW decides the game folder - not what is on screen when the scan is done.
            string? game = ResolveGameAtPress();

            // Directory scan + 360 header reads + planning: never on the UI thread (F9 arrives there).
            var scan = await Task.Run(() => ScanForClip(epoch, requested, nowUtc)).ConfigureAwait(false);
            pins = scan.Pins;
            if (scan.Material == BufferMaterial.Stalled)
            {
                ReportStalled(SaveKind.Clip);
                return null;
            }
            var plan = scan.Plan;
            if (plan is null || plan.Segments.Count == 0)
            {
                Logger.Info("SaveLast: no complete segments yet.");
                BufferInfo?.Invoke(this,
                    L.T("Buffer wurde gerade neu gestartet — noch nicht genug Material. Gleich nochmal.",
                        "Buffer just restarted — not enough material yet. Try again shortly."));
                SignalFailed(SaveKind.Clip, SaveFailureReason.NotEnoughMaterial);
                return null;
            }

            SetDiskPins(plan.Segments);
            var clipsDir = OutputDirectory(game);
            // Two saves can finish within one second: the second one must not replace the first.
            var outputPath = FFmpegJobRules.UniquePath(
                Path.Combine(clipsDir, $"Clip_{Clock().ToLocalTime():yyyy-MM-dd_HH-mm-ss}.mp4"), File.Exists);
            // Written as .part and renamed on success, so the gallery never lists a half-written clip.
            var partPath = ClipOutputFiles.PartPathFor(outputPath);
            long concatBytes = (long)Math.Ceiling(plan.TotalBytes * 1.10) + SaveWriteMargin;
            // FinishAsync may copy the whole part if a rename fails.
            long workspace = 2 * concatBytes + (fromMemory ? plan.TotalBytes : 0) + SaveWriteMargin;
            if (!TryReserveOutput(epoch, clipsDir, partPath, null, workspace, 0, out _))
            {
                ReportSaveSpaceFailure(SaveKind.Clip);
                return null;
            }
            SignalStarted(SaveKind.Clip);

            int clipSeconds = (int)Math.Ceiling(plan.TotalDuration.TotalSeconds);
            var startedUtc = DateTime.UtcNow;
            _currentSave = new SaveProgressInfo(SaveKind.Clip, clipSeconds, 0, SavePhase.Copying, TimeSpan.Zero);

            // From RAM the picked segments are written out first (one hidden .ts per uninterrupted run, next to the clip),
            // then they are unpinned: the ring records on during the concat without having to hold them.
            IReadOnlyList<SegmentCandidate> inputs = plan.Segments;
            if (fromMemory)
            {
                var lastSignal = DateTime.MinValue;
                inputs = await MemoryClipMaterializer.MaterializeAsync(plan.Segments,
                    r => ClipOutputFiles.TempPathFor(outputPath, $"{r}.ts"), temps, written =>
                    {
                        // Copying out is the first half of the progress, the concat the second.
                        var info = new SaveProgressInfo(SaveKind.Clip, clipSeconds,
                            0.5 * ClipSavePolicy.Fraction(written, plan.TotalBytes), SavePhase.Copying, DateTime.UtcNow - startedUtc);
                        _currentSave = info;
                        if (DateTime.UtcNow - lastSignal < ConcatWatch.PollInterval) return;
                        lastSignal = DateTime.UtcNow;
                        SignalProgress(info);
                    }, _disposeCts.Token).ConfigureAwait(false);
                pins?.Dispose();
                pins = null;
            }

            listPath = ClipOutputFiles.TempPathFor(outputPath, "list.txt");
            await WriteHelperFileAsync(listPath, string.Join("\n", ClipStitcher.ConcatListLines(inputs)) + "\n", hidden: true)
                .ConfigureAwait(false);

            // Gaps become chapters (ffmetadata is a second ffmpeg input; the concat demuxer has no chapter option).
            string? chapters = null;
            if (plan.Chapters.Count > 0)
            {
                chaptersPath = ClipOutputFiles.TempPathFor(outputPath, "chapters.txt");
                await WriteHelperFileAsync(chaptersPath, ClipStitcher.ChapterMetadata(plan.Chapters), hidden: true).ConfigureAwait(false);
                chapters = chaptersPath;
            }

            bool faststart = ClipSavePolicy.UseFaststart(plan.TotalBytes);
            var args = FFmpegCommandBuilder.BuildConcat(listPath, partPath, faststart, chapters, audioVideoOnly: fromMemory);

            // Pinned disk segments cannot be reused or pruned. A slow copy may proceed
            // while it keeps making progress within the save deadline.
            long expectedBytes = fromMemory ? (long)(plan.TotalBytes * 0.97) : plan.TotalBytes;
            var expected = new ConcatExpectation(expectedBytes, 0);
            var run = await RunWatchedFfmpegAsync(args, partPath, clipSeconds, expected: expected,
                byteLimit: concatBytes,
                priority: ProcessPriorityClass.AboveNormal,   // only a copy, yet next to a game it took up to 10 s at Normal
                onOutputLength: len =>
                {
                    double fraction = ClipSavePolicy.Fraction(len, expectedBytes);
                    var info = new SaveProgressInfo(SaveKind.Clip, clipSeconds,
                        fromMemory ? 0.5 + 0.5 * fraction : fraction,
                        ClipSavePolicy.Phase(len, expectedBytes, faststart),
                        DateTime.UtcNow - startedUtc);
                    _currentSave = info;
                    SignalProgress(info);
                }).ConfigureAwait(false);

            if (run.SpaceLimit)
            {
                ClipOutputFiles.Discard(partPath);
                ReportSaveSpaceFailure(SaveKind.Clip);
                return null;
            }
            if (run.AbortedBy is { } why)
            {
                ClipOutputFiles.Discard(partPath);
                Logger.Warn($"SaveLast: concat aborted ({why}) after {plan.Segments.Count} segments — output discarded.");
                BufferError?.Invoke(this, L.T("Clip-Erstellung hat zu lange gedauert und wurde abgebrochen.",
                                              "Clip creation took too long and was aborted."));
                SignalFailed(SaveKind.Clip, SaveFailureReason.Aborted);
                return null;
            }

            int exitCode = run.ExitCode;
            var outcome = await ClipOutputFiles.FinishAsync(partPath, outputPath, exitCode).ConfigureAwait(false);
            if (outcome == FinishOutcome.RenameFailed)
            {
                // The clip itself is fine and still on disk as .part - tell the user where, not "concat code 0".
                BufferError?.Invoke(this, L.T($"Clip gespeichert, aber Umbenennen fehlgeschlagen: {partPath}",
                                              $"Clip saved, but renaming failed: {partPath}"));
                SignalFailed(SaveKind.Clip, SaveFailureReason.RenameFailed);
                return null;
            }
            if (outcome == FinishOutcome.Published)
            {
                // F9 used to leave no trace at all, which turned one bad clip into file
                // forensics. One line is enough to answer "what did it actually grab".
                long outBytes = new FileInfo(outputPath).Length;
                double ageSec = (DateTime.UtcNow - plan.Segments[^1].EndUtc).TotalSeconds;
                Logger.Info($"SaveLast: {plan.Segments.Count} segments ≈{plan.TotalDuration.TotalSeconds:0}s gaps={plan.Gaps.Count} faststart={faststart} " +
                            $"(newest {ageSec:0.0}s old) → {Path.GetFileName(outputPath)} ({outBytes / (1024 * 1024)} MB)");
                ReplaySaved?.Invoke(this, new ReplaySavedInfo(outputPath, plan.TotalDuration.TotalSeconds,
                    requested, game, plan.Gaps, outBytes));
                return outputPath;
            }
            else
            {
                BufferError?.Invoke(this, L.T($"Clip-Erstellung fehlgeschlagen (concat code {exitCode}).",
                                              $"Clip creation failed (concat code {exitCode})."));
                SignalFailed(SaveKind.Clip, SaveFailureReason.Failed);
                return null;
            }
        }
        catch (Exception ex)
        {
            // An IO error (clips folder, concat list) used to surface only as a log line from the hotkey handler.
            Logger.Warn("SaveLast: unexpected error: " + ex.Message);
            SignalFailed(SaveKind.Clip, SaveFailureReason.Failed);
            throw;
        }
        finally
        {
            try { if (listPath != null && File.Exists(listPath)) File.Delete(listPath); } catch { }
            try { if (chaptersPath != null && File.Exists(chaptersPath)) File.Delete(chaptersPath); } catch { }
            pins?.Dispose();
            DeleteTemps(temps);
            _currentSave = null;
            ReleaseSave();
            PruneAfterSave();
        }
    }

    /// <summary>A prune that was blocked by the save runs now; off the caller's thread, the folder can hold hundreds of files.</summary>
    private void PruneAfterSave() => _ = Task.Run(PruneOldSegments);

    /// <summary>
    /// The clip length of this press and where it came from: the game's own length (profile of
    /// <see cref="GameExeAtPress"/>) or the standard length when no game is recognised, overridden by a positive
    /// <see cref="ClipSecondsAtPress"/>, and never more than the lookback the ring actually holds
    /// (<see cref="EffectiveDurationSeconds"/>). The ring itself is sized for <see cref="RingLookbackSeconds"/>.
    /// </summary>
    internal PressClip ResolvePressClip()
    {
        int ring = EffectiveDurationSeconds;
        string? exe = null;
        if (GameExeAtPress is { } getExe)
        {
            try { exe = getExe(); }
            catch (Exception ex) { Logger.Warn("Game at press failed: " + ex.Message); }
        }

        var clip = PressClipLength.Resolve(ring, _settings.Current, exe);
        if (ClipSecondsAtPress is { } hook)
        {
            try
            {
                int v = hook();
                if (v > 0) clip = PressClipLength.WithRequested(clip, ring, v);
            }
            catch (Exception ex) { Logger.Warn("Clip length at press failed: " + ex.Message); }
        }
        return clip;
    }

    /// <summary>The length this press saves (see <see cref="ResolvePressClip"/>).</summary>
    internal int RequestedSecondsAtPress() => ResolvePressClip().Seconds;

    /// <summary>
    /// A concat list / chapter file. Next to a RAM save's output it is hidden; any earlier file of that name goes first
    /// (a hidden file cannot be overwritten in place). UTF-8 without BOM: chapter titles carry umlauts.
    /// </summary>
    private static async Task WriteHelperFileAsync(string path, string content, bool hidden)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
        await File.WriteAllTextAsync(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)).ConfigureAwait(false);
        if (hidden) MemoryClipMaterializer.TryHide(path);
    }

    private static void DeleteTemps(List<string> temps)
    {
        foreach (var t in temps)
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try { if (File.Exists(t)) File.Delete(t); break; }
                catch { Thread.Sleep(100); }   // a killed ffmpeg may still hold it for a moment
            }
        }
        temps.Clear();
    }

    /// <summary>
    /// Names the game folder for a capture of the current plan. Set by the composition root;
    /// without it (or with sorting off) everything lands in the clips folder as before.
    /// </summary>
    public Func<CaptureTargetResolver.CapturePlan?, string>? GameFolderFor { get; set; }

    /// <summary>
    /// The game folder, resolved at press time: the footage is the past seconds, and what is on screen
    /// when F9 is hit is the best evidence of which game that was. Evaluated exactly once per save.
    /// </summary>
    private string? ResolveGameAtPress()
    {
        if (!_settings.Current.Output.SortByGame || GameFolderFor is not { } f) return null;
        try { return f(CurrentPlan); }
        catch (Exception ex)
        {
            Logger.Warn("Game folder lookup failed: " + ex.Message);
            return null;
        }
    }

    /// <summary>Clip/GIF target folder for a game folder resolved earlier by <see cref="ResolveGameAtPress"/>.</summary>
    private string OutputDirectory(string? game)
    {
        var o = _settings.Current.Output;
        return GameFolderNaming.PrepareDirectory(o.ClipsFolder, o.SortByGame,
            GameFolderFor is not null ? () => game : null);
    }

    /// <summary>
    /// The ring stopped turning. Refusing is better than handing out an old clip that looks
    /// real, and a restart is the only recovery — the ffmpeg process is still alive, so
    /// nothing times out or crashes on its own.
    /// </summary>
    private void ReportStalled(SaveKind kind)
    {
        Logger.Warn("Replay buffer is stale — no new completed segment. Refusing the clip and restarting.");
        BufferError?.Invoke(this, L.T(
            "Der Buffer liefert keine neuen Daten mehr — der Clip wäre veraltet. Buffer wird neu gestartet.",
            "The buffer stopped producing data — the clip would be stale. Restarting the buffer."));
        SignalFailed(kind, SaveFailureReason.Stale);
        RequestRestart();
    }

    /// <summary>
    /// True when the ring has stopped producing completed segments. Deliberately measured on
    /// the newest COMPLETED segment: the open one keeps its timestamp fresh while it grows,
    /// so it would report health right up to a 46 MB segment nobody can use.
    /// </summary>
    private bool IsStalled(out TimeSpan age, out bool deliveredAny)
    {
        age = TimeSpan.Zero;
        deliveredAny = false;
        if (!IsRunning || string.IsNullOrEmpty(_bufferDir)) return false;
        try
        {
            // A fresh generation needs time to complete its first segment.
            var sinceStart = DateTime.UtcNow - _genStartedUtc;
            if (sinceStart < StallGrace()) return false;
            var stale = BufferHealth.StaleAfter(SegmentSeconds());

            var identity = _currentIdentity;   // read once: not once per file
            // Segments of earlier runs of the same identity stay after a warm restart: only this run's own show it delivered.
            int run = Volatile.Read(ref _generation);
            if (_epoch?.Memory is { } mem)
            {
                // The RAM ring holds complete segments only: the newest one is the measure.
                var segments = mem.Snapshot();
                var newest = segments.LastOrDefault(s => IsIdentity(s.Generation, identity) && s.EndUtc >= _genStartedUtc);
                deliveredAny = segments.Any(s => s.Generation == run);
                age = newest is null ? sinceStart : DateTime.UtcNow - newest.EndUtc;
                return age > stale;
            }
            var (files, open) = SegmentFiles(_bufferDir, run);
            files.RemoveAll(f => !IsIdentity(f.Generation, identity));

            // Nothing completed after the grace period.
            if (files.Count == 0) { age = sinceStart; return true; }

            deliveredAny = StallRestartPolicy.DeliveredByRun(
                files.Select(f => f.Generation).Concat(open is null ? Array.Empty<int>() : new[] { run }), run);
            age = DateTime.UtcNow - files[^1].File.LastWriteTimeUtc;
            return age > stale;
        }
        catch { return false; }
    }

    private int SegmentSeconds() => Math.Max(1, _settings.Current.ReplayBuffer.SegmentDurationSeconds);

    /// <summary>What a fresh generation gets to complete its first segment before the watchdog looks at it.</summary>
    private TimeSpan StallGrace() => BufferHealth.StaleAfter(SegmentSeconds()) + TimeSpan.FromSeconds(SegmentSeconds());

    /// <summary>
    /// The watchdog's answer to a stalled ring (<see cref="StallRestartPolicy"/>): a ring that ran is restarted with its toast;
    /// starts that never delivered a picture back off and go quiet, and a sleeping monitor gets one notice instead of a toast
    /// per restart. Returns whether to restart now and with or without the toast.
    /// </summary>
    private StallAction DecideStall(bool deliveredAny, TimeSpan stalledFor)
    {
        if (deliveredAny)
        {
            _noPictureStreak = 0;
            _sleepAnnounced = false;
            return StallAction.Restart;
        }

        bool asleep = false;
        try
        {
            if (CurrentPlan is { UseWgc: false } plan)
                asleep = StallRestartPolicy.IsAsleep(TopologyNow(), plan.Source.GdiName);
        }
        catch (Exception ex) { Logger.Warn("Replay buffer: reading the display state failed: " + ex.Message); }

        if (asleep && !_sleepAnnounced)
        {
            _sleepAnnounced = true;
            Logger.Warn($"Replay buffer: no picture {stalledFor.TotalSeconds:0}s after the start and the monitor " +
                        $"'{CurrentPlan?.Source.GdiName}' has no device (deep standby) - waiting for it, restarts back off and stay quiet");
            BufferInfo?.Invoke(this, L.T(
                "Monitor im Standby — der Buffer wartet und nimmt wieder auf, sobald der Monitor an ist.",
                "Monitor in standby — the buffer waits and records again as soon as the monitor is on."));
        }

        var action = StallRestartPolicy.Decide(false, asleep, _noPictureStreak, DateTime.UtcNow - _genStartedUtc, StallGrace());
        if (action == StallAction.Wait) return action;
        _noPictureStreak++;
        if (action == StallAction.RestartQuietly)
            Logger.Info($"Replay buffer: still no picture {stalledFor.TotalSeconds:0}s after the start (start {_noPictureStreak} in a row" +
                        $"{(asleep ? ", monitor asleep" : "")}) - restarting quietly, the next one waits " +
                        $"{StallRestartPolicy.NoPictureBackoff(_noPictureStreak).TotalSeconds:0}s longer");
        return action;
    }

    /// <summary>
    /// The segment files in <paramref name="dir"/>, oldest first, without the one ffmpeg is still writing: the highest index
    /// of the running generation. It is told by its name, not by size or age: NTFS brings a directory entry up to date when
    /// the file is closed, so the open file is listed with 0 bytes - unless something (Explorer, a virus scanner) opened and
    /// closed it in between. "Drop the small ones, then the newest" therefore dropped the newest FINISHED segment, and every
    /// clip from the disk ended one segment too early.
    /// </summary>
    private static (List<(FileInfo File, int Generation)> Complete, FileInfo? Open) SegmentFiles(string dir, int runningGeneration)
    {
        var all = new DirectoryInfo(dir).EnumerateFiles("seg_*.mp4")
            .Where(fi => (fi.Attributes & FileAttributes.ReparsePoint) == 0)
            .Select(fi => (File: fi, Parsed: SegmentName.TryParse(fi.Name, out int gen, out int index), Generation: gen, Index: index))
            .Where(f => f.Parsed)
            .ToList();
        var open = all.Where(f => f.Generation == runningGeneration)
            .OrderByDescending(f => f.Index).Select(f => f.File).FirstOrDefault();
        var complete = all.Where(f => f.File != open && f.File.Length > 1024)
            .OrderBy(f => f.File.LastWriteTimeUtc)
            .Select(f => (f.File, f.Generation))
            .ToList();
        return (complete, open);
    }

    /// <summary>
    /// The complete segments of the identity in <paramref name="epoch"/>, oldest→newest: everything the ring holds,
    /// session-filtered, without the segment ffmpeg is still writing (no moov atom yet). Everything that depends on
    /// "the running recording" - identity, generation, folder, ring - comes from the one snapshot.
    /// </summary>
    private (List<SegmentCandidate> Complete, BufferMaterial Material) CollectComplete(BufferEpoch epoch, DateTime nowUtc)
    {
        var ring = epoch.Ring;
        if (epoch.Memory is not null)
            throw new InvalidOperationException("RAM epochs are collected with CollectCompleteMemory");
        var files = SegmentFiles(epoch.BufferDir, epoch.Generation).Complete
            .Where(f => f.File.LastWriteTimeUtc >= _sessionStartUtc && IsIdentity(f.Generation, epoch.Identity))
            .ToList();
        if (files.Count == 0) return (new List<SegmentCandidate>(), BufferMaterial.NotEnoughYet);

        // _sessionStartUtc is the only other time filter, and after hours of uptime it lets
        // everything through. A ring that stopped turning therefore used to be served as
        // "the last N seconds": one real case handed out a single 15-hour-old segment, and
        // did so identically on every press because nothing on disk changed any more.
        if (BufferHealth.Judge(files[^1].File.LastWriteTimeUtc, nowUtc, Math.Max(1, ring.SegmentSeconds)) == BufferMaterial.Stalled)
            return (new List<SegmentCandidate>(), BufferMaterial.Stalled);

        var list = files.Select(f =>
            new SegmentCandidate(f.File.FullName, f.Generation, f.File.LastWriteTimeUtc, f.File.Length, null)).ToList();
        return (list, BufferMaterial.Ok);
    }

    /// <summary>
    /// The RAM counterpart of <see cref="CollectComplete"/>: the complete segments of the epoch's identity, session-
    /// filtered, oldest first - all pinned in one step with the snapshot, so nothing the scan looks at can be evicted
    /// before the save narrows the pin to what it picked. The returned pin is null when the material is not usable.
    /// </summary>
    private (List<SegmentCandidate> Complete, BufferMaterial Material, MemoryPin? Pin) CollectCompleteMemory(
        BufferEpoch epoch, MemorySegmentStore mem, DateTime nowUtc)
    {
        var pin = mem.SnapshotPinned();
        var segments = pin.Segments
            .Where(s => s.EndUtc >= _sessionStartUtc && IsIdentity(s.Generation, epoch.Identity))
            .ToList();
        if (segments.Count == 0)
        {
            pin.Dispose();
            return (new List<SegmentCandidate>(), BufferMaterial.NotEnoughYet, null);
        }
        if (BufferHealth.Judge(segments[^1].EndUtc, nowUtc, Math.Max(1, epoch.Ring.SegmentSeconds)) == BufferMaterial.Stalled)
        {
            pin.Dispose();
            return (new List<SegmentCandidate>(), BufferMaterial.Stalled, null);
        }
        var list = segments.Select(s => new SegmentCandidate($"ram:{s.Generation}:{s.Sequence}", s.Generation, s.EndUtc,
            s.Bytes, s.Duration) { Memory = s }).ToList();
        return (list, BufferMaterial.Ok, pin);
    }

    /// <summary>Complete segments of either store; RAM ones come pinned (see <see cref="CollectCompleteMemory"/>).</summary>
    private (List<SegmentCandidate> Complete, BufferMaterial Material, MemoryPin? Pin) CollectAny(BufferEpoch epoch, DateTime nowUtc)
    {
        if (epoch.Memory is { } mem) return CollectCompleteMemory(epoch, mem, nowUtc);
        var (complete, material) = CollectComplete(epoch, nowUtc);
        return (complete, material, null);
    }

    /// <summary>Swaps the broad scan pin for one on the picked segments only.</summary>
    private static MemoryPin? NarrowPin(BufferEpoch epoch, MemoryPin? broad, IEnumerable<SegmentCandidate> picked)
    {
        if (broad is null || epoch.Memory is not { } mem) return null;
        var narrow = mem.Pin(picked.Where(c => c.Memory is not null).Select(c => c.Memory!));
        broad.Dispose();
        return narrow;
    }

    /// <summary>
    /// Picks and plans a clip: with stitching on, everything inside the lookback window (holes become gaps with
    /// chapters), otherwise only the newest uninterrupted run. Runs on a worker thread.
    /// </summary>
    private ClipScan ScanForClip(BufferEpoch epoch, int requestedSeconds, DateTime nowUtc)
    {
        var (complete, material, broad) = CollectAny(epoch, nowUtc);
        try { return PlanClip(epoch, requestedSeconds, nowUtc, complete, material, broad); }
        catch
        {
            broad?.Dispose();   // pinned segments must never outlive a failed scan
            throw;
        }
    }

    private ClipScan PlanClip(BufferEpoch epoch, int requestedSeconds, DateTime nowUtc, List<SegmentCandidate> complete,
        BufferMaterial material, MemoryPin? broad)
    {
        var ring = epoch.Ring;
        if (material == BufferMaterial.Stalled) return new ClipScan(BufferMaterial.Stalled, null);
        if (complete.Count == 0) return new ClipScan(BufferMaterial.NotEnoughYet, null);

        IReadOnlyList<SegmentCandidate> selected;
        if (_settings.Current.ReplayBuffer.StitchAcrossGaps)
        {
            selected = ClipStitcher.SelectWindow(complete, nowUtc, requestedSeconds, ring.PickCount);
        }
        else
        {
            // Only the newest uninterrupted run counts as "just now".
            int start = BufferHealth.ContiguousTailStart(complete.Select(c => c.EndUtc).ToList(), ring.SegmentSeconds);
            selected = complete.Skip(start).TakeLast(ring.PickForSeconds(requestedSeconds)).ToList();
        }

        // The real durations drive the concat list, the chapters and the saved length (one number for all three); an
        // unreadable header (segment still open) drops the segment. A disk segment counts until the end of its last
        // video frame, not until the movie header: the audio overhang would push every following segment back and leave
        // a hole in the video at each seam (see ClipStitcher.ConcatListLines). RAM segments know theirs from the key
        // frame timestamps.
        var withDurations = selected
            .Select(c => c.Memory is not null ? c : c with { Duration = Mp4Duration.TryReadConcatDuration(c.Path, out var d) ? d : null })
            .ToList();

        var current = epoch.Identity;
        var generations = _generations.Values.ToList();
        var suspensions = SuspensionsSnapshot();
        var plan = ClipStitcher.Plan(withDurations,
            (from, to) => ClipStitcher.ClassifyGap(from, to, nowUtc, current, generations, suspensions),
            (run, from, to, gap) => ClipStitcher.ChapterTitle(run, from, to, gap, LocalClock));
        return new ClipScan(BufferMaterial.Ok, plan, NarrowPin(epoch, broad, plan.Segments));
    }

    /// <summary>The newest uninterrupted run, capped to <paramref name="neededSegments"/> (a GIF never jumps across a gap).</summary>
    private GifScan ScanForGif(BufferEpoch epoch, int neededSegments, DateTime nowUtc)
    {
        var ring = epoch.Ring;
        var (complete, material, broad) = CollectAny(epoch, nowUtc);
        if (material != BufferMaterial.Ok) return new GifScan(material, Array.Empty<SegmentCandidate>());

        int start = BufferHealth.ContiguousTailStart(complete.Select(c => c.EndUtc).ToList(), ring.SegmentSeconds);
        var pick = complete.Skip(start).TakeLast(Math.Max(1, neededSegments)).ToList();
        return new GifScan(BufferMaterial.Ok, pick, NarrowPin(epoch, broad, pick));
    }

    /// <summary>
    /// Save the last few seconds of the buffer as a looping GIF. Shares the save
    /// reentrancy guard with <see cref="SaveLastAsync"/> (both drive one concat ffmpeg).
    /// Two steps: stream-copy the covering segments into a temp mp4, then GIF its last
    /// N seconds via a palette pass.
    /// </summary>
    public async Task<string?> SaveGifAsync()
    {
        if (!TryClaimSave())
        {
            BufferInfo?.Invoke(this, ClipSavePolicy.BusyMessage(_currentSave, SaveKind.Gif));
            SignalFailed(SaveKind.Gif, SaveFailureReason.Busy);
            return null;
        }
        string? tempMp4 = null;
        string? listPath = null;
        MemoryPin? pins = null;
        var temps = new List<string>();
        try
        {
            var epoch = _epoch;   // one snapshot of the running recording for the whole save (see SaveLastAsync)
            if (!IsRunning || epoch is null)
            {
                BufferInfo?.Invoke(this, L.T("Buffer läuft gerade nicht — gleich nochmal.", "Buffer isn't running right now — try again shortly."));
                SignalFailed(SaveKind.Gif, SaveFailureReason.NotRunning);
                return null;
            }

            var g = _settings.Current.Gif;
            int gifSec = Math.Clamp(g.DurationSeconds, 1, 30);
            var ring = epoch.Ring;   // the running ffmpeg's ring, not what the settings say now
            int segSec = ring.SegmentSeconds;
            // +1 so the trim has enough material; never more than the ring hands out, or the
            // oldest segment would sit inside the overwrite reserve.
            int neededSegments = ring.ClampPick((int)Math.Ceiling((double)gifSec / segSec) + 1);
            var nowUtc = DateTime.UtcNow;
            string? game = ResolveGameAtPress();

            var scan = await Task.Run(() => ScanForGif(epoch, neededSegments, nowUtc)).ConfigureAwait(false);
            pins = scan.Pins;
            if (scan.Material == BufferMaterial.Stalled)
            {
                ReportStalled(SaveKind.Gif);
                return null;
            }
            var pick = scan.Pick;
            if (pick.Count == 0)
            {
                BufferInfo?.Invoke(this, L.T("Noch nicht genug Material für ein GIF. Gleich nochmal.",
                                             "Not enough material for a GIF yet. Try again shortly."));
                SignalFailed(SaveKind.Gif, SaveFailureReason.NotEnoughMaterial);
                return null;
            }

            SetDiskPins(pick);
            var clipsDir = OutputDirectory(game);
            var outputPath = Path.Combine(clipsDir, $"Gif_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.gif");
            var partPath = ClipOutputFiles.PartPathFor(outputPath);
            tempMp4 = ClipOutputFiles.TempPathFor(outputPath, "src");
            listPath = ClipOutputFiles.TempPathFor(outputPath, "list.txt");
            bool fromMemory = epoch.Memory is not null;
            long inputBytes = pick.Sum(f => f.Bytes);
            long concatBytes = (long)Math.Ceiling(inputBytes * 1.10) + SaveWriteMargin;
            long workspace = concatBytes + (fromMemory ? inputBytes : 0) + SaveWriteMargin;
            if (!TryReserveOutput(epoch, clipsDir, partPath, tempMp4, workspace, 1L << 30, out long gifLimit))
            {
                ReportSaveSpaceFailure(SaveKind.Gif);
                return null;
            }
            SignalStarted(SaveKind.Gif);

            // 1) concat the covering segments into a temp mp4 (stream copy, instant). From RAM the segments are written
            //    out first, like for a clip, and every helper file sits next to the GIF (hidden, deleted afterwards).
            IReadOnlyList<SegmentCandidate> inputs = pick;
            if (fromMemory)
            {
                inputs = await MemoryClipMaterializer.MaterializeAsync(pick,
                    r => ClipOutputFiles.TempPathFor(outputPath, $"{r}.ts"), temps, null, _disposeCts.Token).ConfigureAwait(false);
                pins?.Dispose();
                pins = null;
            }
            await WriteHelperFileAsync(listPath, string.Join("\n", ClipStitcher.ConcatListLines(inputs)) + "\n", hidden: true)
                .ConfigureAwait(false);
            var concat = await RunWatchedFfmpegAsync(FFmpegCommandBuilder.BuildConcat(listPath, tempMp4, audioVideoOnly: fromMemory),
                tempMp4, pick.Count * segSec, expected: new ConcatExpectation(inputBytes, 0), byteLimit: concatBytes).ConfigureAwait(false);
            if (!concat.Succeeded || !File.Exists(tempMp4))
            {
                if (concat.SpaceLimit)
                {
                    ReportSaveSpaceFailure(SaveKind.Gif);
                    return null;
                }
                if (concat.AbortedBy is { } concatWhy)
                    Logger.Warn($"SaveGif: concat aborted ({concatWhy}) — GIF not created.");
                BufferError?.Invoke(this, L.T("GIF-Erstellung fehlgeschlagen (Concat).", "GIF creation failed (concat)."));
                SignalFailed(SaveKind.Gif, concat.AbortedBy is null ? SaveFailureReason.Failed : SaveFailureReason.Aborted);
                return null;
            }

            // 2) last gifSec seconds of the temp mp4 → gif. palettegen needs every frame before
            // it emits the first byte, so the output is silent for the whole analysis pass: the
            // 20 s stall rule would kill a healthy encode, only the absolute cap applies here.
            var encode = await RunWatchedFfmpegAsync(
                FFmpegCommandBuilder.BuildGif(tempMp4, partPath, gifSec, g.Framerate, g.Width),
                partPath, gifSec, stallLimit: ConcatWatch.SafetyCap(gifSec), byteLimit: gifLimit).ConfigureAwait(false);
            if (encode.SpaceLimit)
            {
                ClipOutputFiles.Discard(partPath);
                ReportSaveSpaceFailure(SaveKind.Gif);
                return null;
            }
            if (encode.AbortedBy is { } why)
            {
                ClipOutputFiles.Discard(partPath);
                Logger.Warn($"SaveGif: encode aborted ({why}) — output discarded.");
                BufferError?.Invoke(this, L.T("GIF-Erstellung fehlgeschlagen.", "GIF creation failed."));
                SignalFailed(SaveKind.Gif, SaveFailureReason.Aborted);
                return null;
            }

            var outcome = await ClipOutputFiles.FinishAsync(partPath, outputPath, encode.ExitCode).ConfigureAwait(false);
            if (outcome == FinishOutcome.RenameFailed)
            {
                BufferError?.Invoke(this, L.T($"GIF gespeichert, aber Umbenennen fehlgeschlagen: {partPath}",
                                              $"GIF saved, but renaming failed: {partPath}"));
                SignalFailed(SaveKind.Gif, SaveFailureReason.RenameFailed);
                return null;
            }
            if (outcome != FinishOutcome.Published)
            {
                BufferError?.Invoke(this, L.T("GIF-Erstellung fehlgeschlagen.", "GIF creation failed."));
                SignalFailed(SaveKind.Gif, SaveFailureReason.Failed);
                return null;
            }

            GifSaved?.Invoke(this, outputPath);
            return outputPath;
        }
        catch (Exception ex)
        {
            Logger.Warn("SaveGif: unexpected error: " + ex.Message);
            SignalFailed(SaveKind.Gif, SaveFailureReason.Failed);
            throw;
        }
        finally
        {
            try { if (listPath != null && File.Exists(listPath)) File.Delete(listPath); } catch { }
            try { if (tempMp4 != null && File.Exists(tempMp4)) File.Delete(tempMp4); } catch { }
            pins?.Dispose();
            DeleteTemps(temps);
            ReleaseSave();
            PruneAfterSave();
        }
    }

    /// <summary>Test seam: the ffmpeg.exe the one-shot concat/gif runs use (null = the usual lookup).</summary>
    internal string? FfmpegPathOverride { get; set; }

    /// <summary>Outcome of <see cref="RunWatchedFfmpegAsync"/>. AbortedBy is set when we killed ffmpeg.</summary>
    private readonly record struct WatchedRun(int ExitCode, ConcatVerdict? AbortedBy, bool SpaceLimit = false)
    {
        public bool Succeeded => AbortedBy is null && !SpaceLimit && ExitCode == 0;
    }

    /// <summary>
    /// Runs a one-shot ffmpeg (concat/gif) on the shared concat slot and waits for it while
    /// <paramref name="outputPath"/> keeps growing (<see cref="ConcatWatch"/>). A hung process
    /// is killed; a slow but working one is left alone. Never throws for a missing ffmpeg.
    /// <paramref name="onOutputLength"/> gets the sampled output size once per poll (progress).
    /// </summary>
    private async Task<WatchedRun> RunWatchedFfmpegAsync(string args, string outputPath, int clipSeconds,
        TimeSpan? stallLimit = null, ConcatExpectation? expected = null, Action<long>? onOutputLength = null,
        long byteLimit = 0, ProcessPriorityClass? priority = null)
    {
        // FFmpeg can cross -fs by one packet and still return success. Leave space
        // for its final packet/trailer and discard output which may have been truncated.
        long muxLimit = byteLimit > 0 ? byteLimit - SaveWriteMargin / 2 : 0;
        if (muxLimit > 0)
        {
            int outputArg = args.LastIndexOf($"\"{outputPath}\"", StringComparison.Ordinal);
            args = args.Insert(outputArg, $"-fs {muxLimit} ");
        }
        _concatFfmpeg?.Dispose();
        _concatFfmpeg = new FFmpegService(FfmpegPathOverride) { Priority = priority };
        if (!_concatFfmpeg.IsAvailable()) return new WatchedRun(-1, null);
        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _concatFfmpeg.Exited += (_, code) => tcs.TrySetResult(code);
        _concatFfmpeg.Start(args);

        var watch = new ConcatWatch(DateTime.UtcNow, clipSeconds, stallLimit, expected);
        while (true)
        {
            var done = await Task.WhenAny(tcs.Task, Task.Delay(ConcatWatch.PollInterval)).ConfigureAwait(false);
            if (done == tcs.Task)
                return new WatchedRun(await tcs.Task.ConfigureAwait(false), null,
                    muxLimit > 0 && OutputLength(outputPath) >= muxLimit);

            long length = OutputLength(outputPath);
            if (onOutputLength is not null)
            {
                try { onOutputLength(length); }
                catch (Exception ex) { Logger.Warn("Save progress handler threw: " + ex.Message); }
            }
            var verdict = watch.Observe(DateTime.UtcNow, length);
            if (verdict != ConcatVerdict.Progressing)
            {
                try { _concatFfmpeg?.Dispose(); } catch { }
                return new WatchedRun(-1, verdict);
            }
        }
    }

    /// <summary>
    /// Current size of a file another process is still writing. Asks the open handle rather than
    /// the directory entry, which NTFS updates lazily for a file that is being written - a stale
    /// size would read as "stopped growing" and abort a healthy concat.
    /// </summary>
    private static long OutputLength(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return fs.Length;
        }
        catch (FileNotFoundException) { return 0; }
        catch (DirectoryNotFoundException) { return 0; }
        catch
        {
            try { return new FileInfo(path).Length; } catch { return 0; }
        }
    }

    /// <summary>
    /// The fast companion of the watchdog, every second: RAM mode checks the free RAM (the 30 s watchdog would be late
    /// when a game loads), disk mode keeps the ring hidden except for the slots ffmpeg reopens next (<see cref="SegmentVisibility"/>).
    /// </summary>
    private void StartMaintenance(CancellationToken token)
    {
        _ = Task.Run(async () =>
        {
            var nextGuard = DateTime.UtcNow + MemoryGuardInterval;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                    var epoch = _epoch;
                    if (epoch is null) continue;
                    if (epoch.Memory is not null)
                    {
                        // The one place the running buffer checks the free RAM (the 30 s watchdog does not).
                        if (DateTime.UtcNow < nextGuard) continue;
                        nextGuard = DateTime.UtcNow + MemoryGuardInterval;
                        GuardMemory();
                    }
                    else
                    {
                        PruneOldSegments();
                        if (await GuardDiskAsync(epoch, token).ConfigureAwait(false)) return;
                    }
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { Logger.Warn("Buffer maintenance failed: " + ex.Message); }
            }
        }, token);
    }

    /// <summary>
    /// Low-RAM guard of the RAM ring: below the safety floor (<see cref="BufferStoragePlanner.SafetyFloorBytes"/>) the ring
    /// gives back the difference, oldest footage first, and the lookback shortens - one toast per session - instead of the
    /// game running out of memory. The freed blocks are collected at once (otherwise the OS sees nothing freed), and a second
    /// cut needs both a settle time and a gen-2 collection since the last one - without that hysteresis the guard kept
    /// cutting every tick for memory that was already free but not yet collected. Once there is room again for a while the
    /// lookback grows back (<see cref="GrowMemory"/>). A cut below the configured length is remembered until then, and Auto
    /// prefers the disk at a cold start in between (<see cref="StorageInputs"/>).
    /// Runs from one loop at a time (maintenance while recording, the pause guard while suspended).
    /// </summary>
    private void GuardMemory()
    {
        if (Interlocked.CompareExchange(ref _guarding, 1, 0) != 0) return;
        try
        {
            // A (re)start decides about store and budget itself; a cut next to it would leave the cap of one decision with
            // the budget of the other. Skipping a tick is enough: the next one is three seconds away.
            if (!_lifecycleLock.Wait(0)) return;
            try { CheckMemory(); }
            finally { _lifecycleLock.Release(); }
        }
        finally { Interlocked.Exchange(ref _guarding, 0); }
    }

    // Assumes _lifecycleLock is held.
    private void CheckMemory()
    {
        var mem = _memory;
        if (mem is null) return;
        var now = Clock();
        if (_memoryCutGen2 >= 0 && (now - _memoryCutUtc < MemoryCutSettle || GC.CollectionCount(2) <= _memoryCutGen2))
            return;
        if (ReadRam() is not { } ram) return;
        var s = _settings.Current;
        int seg = Math.Max(1, _runningRing.SegmentSeconds);
        // What the ring really records, not the largest monitor: a Full HD game next to an ultrawide holds more seconds in
        // the same bytes. Paused for a recording there is no plan, the ring still holds the last source.
        long video = FFmpegCommandBuilder.EffectiveBitrate(s, CurrentPlan?.Source ?? _lastStartedSource);
        int tracks = ExpectedAudioTracks(s);
        long minimum = BufferStoragePlanner.EstimateRingBytes(DurationText.MinSeconds, seg, video, tracks);
        if (BufferStoragePlanner.ShrinkBudget(mem.BudgetBytes, mem.BytesInUse, ram, minimum) is not { } budget)
        {
            if (_memoryCause is { Reason: LookbackLimit.LowRam } cause) _memoryCause = cause with { Bytes = ram.AvailableBytes };
            GrowMemory(mem, now, ram, seg, video, tracks);
            return;
        }

        long freed = mem.SetBudget(budget);
        mem.TrimPool();
        _memoryGrowth.Reset();
        _memoryCutUtc = now;
        _memoryCutGen2 = GC.CollectionCount(2);
        CollectFreedMemory();

        int seconds = BufferStoragePlanner.LookbackForBytes(budget, RingLookbackSeconds, seg, video, tracks);
        int cap = _memoryCapSeconds;
        if (cap == 0 || seconds < cap) _memoryCapSeconds = seconds;
        _memoryLimited = EffectiveDurationSeconds < RingLookbackSeconds;
        _memoryCause = new LimitCause(LookbackLimit.LowRam, ram.AvailableBytes);
        if (_memoryLimited) _record.WriteLowMemory(now);
        Logger.Warn($"RAM buffer: only {DiskPlan.FormatBytes(ram.AvailableBytes)} RAM free (floor {DiskPlan.FormatBytes(BufferStoragePlanner.SafetyFloorBytes(ram.TotalBytes))}) - " +
                    $"budget {DiskPlan.FormatBytes(budget)}, freed {DiskPlan.FormatBytes(freed)}, lookback {DurationText.Format(EffectiveDurationSeconds)}");
        if (!_memoryLimited || _lowMemoryAnnounced) return;
        _lowMemoryAnnounced = true;
        BufferInfo?.Invoke(this, L.T(
            $"Wenig freier Arbeitsspeicher: Der Replay-Buffer gibt RAM frei und hält nur noch {DurationText.Format(EffectiveDurationSeconds)} Rückblick, damit das Spiel genug hat. Sobald wieder genug frei ist, wird der Rückblick von selbst länger.",
            $"Low free RAM: the replay buffer gives memory back and keeps only {DurationText.Format(EffectiveDurationSeconds)} of lookback so the game has enough. The lookback grows again by itself once enough RAM is free."));
    }

    /// <summary>
    /// The way back after a cut (or after a start with too little free RAM): when there was room for a longer lookback for
    /// a whole minute (<see cref="GrowthWindow"/>), the ring gets the budget for it - up to the configured length and the RAM
    /// limit of the settings, as a fresh start would decide. Not while a clip is saved: its pins count against the budget.
    /// Assumes _lifecycleLock is held.
    /// </summary>
    private void GrowMemory(MemorySegmentStore mem, DateTime now, RamStatus ram, int seg, long video, int tracks)
    {
        var s = _settings.Current;
        long limit = (long)BufferStoragePlanner.EffectiveMaxMemoryMB(s.ReplayBuffer.MaxMemoryMB, ram.TotalBytes) << 20;
        int current = EffectiveDurationSeconds;
        if (mem.BudgetBytes >= limit && current >= RingLookbackSeconds) return;

        // The ceiling is estimated like the start does it (the largest monitor), so both end up at the same length.
        int ceiling = BufferStoragePlanner.LookbackForBytes(limit, RingLookbackSeconds, seg, FFmpegCommandBuilder.MaxEffectiveBitrate(s), tracks);
        int seconds = _memoryGrowth.Observe(now, BufferStoragePlanner.GrowTo(current, mem.BudgetBytes, ceiling, limit,
            mem.BytesInUse, ram, seg, video, tracks));
        if (seconds == 0 || Volatile.Read(ref _saving) != 0) return;
        _memoryGrowth.Reset();

        long budget = seconds >= ceiling ? limit : Math.Min(limit, BufferStoragePlanner.EstimateRingBytes(seconds, seg, video, tracks));
        mem.SetBudget(budget);
        bool full = seconds >= RingLookbackSeconds;
        _memoryCapSeconds = full ? 0 : seconds;
        _memoryLimited = !full;
        _memoryCause = full ? null
            : seconds >= ceiling ? new LimitCause(LookbackLimit.RamLimit, limit)
            : new LimitCause(LookbackLimit.LowRam, ram.AvailableBytes);
        // The shortage is over: nothing is left to warn the next start about.
        if (full) _record.WriteLowMemory(null);
        ApplyRingLength();
        Logger.Info($"RAM buffer: {DiskPlan.FormatBytes(ram.AvailableBytes)} RAM free for {GrowthWindow.QuietTime.TotalSeconds:0} s - " +
                    $"lookback {DurationText.Format(current)} -> {DurationText.Format(EffectiveDurationSeconds)}, budget {DiskPlan.FormatBytes(budget)}");
    }

    /// <summary>
    /// The lookback changed while ffmpeg runs. That needs no restart: the segment muxer runs without a wrap and the RAM ring
    /// has none, so the length is only what saves pick from (the epoch's ring), what prune keeps and the age limit of the
    /// RAM ring. Assumes _lifecycleLock is held.
    /// </summary>
    private void ApplyRingLength()
    {
        var ring = RingPlan.Create(EffectiveDurationSeconds, _runningRing.SegmentSeconds);
        _runningRing = ring;
        if (_epoch is { } epoch) _epoch = epoch with { Ring = ring };
        _memory?.SetAgeLimit(TimeSpan.FromSeconds(SegmentRetention.AgeWindowSeconds(ring, ring)));
    }

    /// <summary>
    /// A run that records far fewer pictures than set looks healthy everywhere else: say it once per session and settings,
    /// with what helps, and leave the number of every run in the log. No restart - it would only cost footage and the next run would be as slow.
    /// </summary>
    internal void CheckFrameRate()
    {
        if (_rateWatch is not { } watch || _epoch is not { } epoch) return;
        try
        {
            if (!watch.ShouldReport(NewestPictures(epoch, FrameRateWatch.SegmentsInARow), out double fps)) return;
            string measured = fps.ToString("0", CultureInfo.InvariantCulture);
            Logger.Warn($"ReplayBuffer: only {fps.ToString("0.0", CultureInfo.InvariantCulture)} of {watch.Fps} pictures per second " +
                        $"in the last {FrameRateWatch.SegmentsInARow} segments of generation {epoch.Generation} ({epoch.Identity.Stream})");
            if (_rateHintFor == epoch.Identity.SettingsKey) return;
            _rateHintFor = epoch.Identity.SettingsKey;
            BufferInfo?.Invoke(this, L.T(
                $"Die Aufnahme schafft nur {measured} von {watch.Fps} Bildern pro Sekunde. Unter Video Auflösung, Qualität oder Framerate senken.",
                $"The recording only manages {measured} of {watch.Fps} pictures per second. Lower the resolution, quality or frame rate under Video."));
        }
        catch (Exception ex) { Logger.Warn("Replay buffer: counting the recorded pictures failed: " + ex.Message); }
    }

    /// <summary>The newest <paramref name="count"/> completed segments of the run in <paramref name="epoch"/>, oldest first.</summary>
    private static List<SegmentPictures> NewestPictures(BufferEpoch epoch, int count)
    {
        if (epoch.Memory is { } mem)
            return mem.Snapshot().Where(s => s.Generation == epoch.Generation).TakeLast(count)
                      .Select(s => new SegmentPictures(s.EndUtc, s.Duration, s.Pictures)).ToList();

        var files = new DirectoryInfo(epoch.BufferDir).EnumerateFiles("seg_*.mp4")
            .Where(f => SegmentName.TryParseGeneration(f.Name, out int g) && g == epoch.Generation)
            .OrderBy(f => f.LastWriteTimeUtc)
            .ToList();
        var pictures = new List<SegmentPictures>();
        // The newest file is the open one: it has no index yet.
        foreach (var f in files.SkipLast(1).TakeLast(count))
            if (Mp4Index.TryRead(f.FullName) is { } index)
                pictures.Add(new SegmentPictures(f.LastWriteTimeUtc,
                    TimeSpan.FromSeconds(index.VideoEndSeconds - index.FileSeconds[0]), index.FrameCount));
        return pictures;
    }

    private void StartWatchdog()
    {
        // A run that died on its own (no StopCore since) left its watchdog running - an automatic restart must not stack them.
        _watchdogCts?.Cancel();
        _watchdogCts = new CancellationTokenSource();
        var token = _watchdogCts.Token;
        StartMaintenance(token);
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);

                    // A wedged ffmpeg does not exit, so nothing else here would ever notice:
                    // the process lives, the open segment keeps growing, and every F9 then
                    // returns the same stale footage. Restarting is the only way back.
                    if (IsStalled(out var stalledFor, out bool delivered))
                    {
                        // A full drive stalls ffmpeg too - restarting it in a loop would only make that worse.
                        if (DiskRingDriveFull(out long freeStalled, out string driveStalled))
                        {
                            await StopForFullDiskAsync(driveStalled, freeStalled).ConfigureAwait(false);
                            return;
                        }
                        var action = DecideStall(delivered, stalledFor);
                        if (action != StallAction.Wait)
                        {
                            if (action == StallAction.Restart)
                            {
                                Logger.Warn($"Replay buffer stalled: no completed segment for {stalledFor.TotalSeconds:0}s — restarting.");
                                BufferError?.Invoke(this, L.T(
                                    $"Buffer lieferte {stalledFor.TotalSeconds:0}s lang keine neuen Daten — wurde neu gestartet.",
                                    $"Buffer produced no new data for {stalledFor.TotalSeconds:0}s — restarted."));
                            }
                            await RestartIfRunningAsync().ConfigureAwait(false);
                            return;   // the restart starts a fresh watchdog
                        }
                    }
                    else if (delivered)
                    {
                        // Pictures again: the next start that delivers nothing is a new episode.
                        _noPictureStreak = 0;
                        _sleepAnnounced = false;
                    }

                    CheckFrameRate();
                    PruneOldSegments();
                    // Something of the user's appeared in our hidden folder: it becomes visible again.
                    if (_folderProblem is null) SegmentVisibility.UpdateFolder(_bufferDir, IsOurFolder(_bufferDir));

                    // The RAM ring has a hard budget and no files; its free-RAM guard runs in the maintenance loop.
                    if (_epoch?.Memory is not null) continue;

                    // A 30-minute ring is gigabytes: watch the drive, not just the ring.
                    long total = 0, largest = 0;
                    int count = 0;
                    foreach (var f in Directory.EnumerateFiles(_bufferDir, "seg_*.mp4"))
                    {
                        try
                        {
                            long len = new FileInfo(f).Length;
                            total += len;
                            largest = Math.Max(largest, len);
                            count++;
                        }
                        catch { }
                    }
                    // The limit follows the same keep rule as prune: a fixed byte cap restarted a
                    // perfectly healthy ring every 30 s once it held two rings of high-bitrate
                    // footage. Only prune failing to keep up can exceed this.
                    var keep = EffectiveKeep();
                    if (BufferHealth.IsRunaway(total, keep, largest))
                    {
                        long limit = BufferHealth.RunawayLimitBytes(keep, largest);
                        Logger.Warn($"Replay buffer holds {total / (1024 * 1024)} MiB in {count} segments, over the ring limit of " +
                                    $"{limit / (1024 * 1024)} MiB (keep={keep}, largest segment {largest / (1024 * 1024)} MiB) — prune is not keeping up, restarting.");
                        BufferError?.Invoke(this, L.T(
                            $"Buffer-Ordner ist auf {total / (1024 * 1024)} MiB angewachsen (Limit {limit / (1024 * 1024)} MiB) — wird neu gestartet.",
                            $"Buffer folder grew to {total / (1024 * 1024)} MiB (limit {limit / (1024 * 1024)} MiB) — restarting."));
                        await RestartIfRunningAsync().ConfigureAwait(false);
                        return;
                    }
                }
                catch (OperationCanceledException) { return; }
                catch { /* ignore */ }
            }
        }, token);
    }

    /// <summary>Stops the buffer for good (Enabled stays as the user set it) and says why.</summary>
    private async Task StopForFullDiskAsync(string drive, long freeBytes)
    {
        Logger.Warn($"Replay buffer: drive {drive} is almost full - stopping the buffer.");
        await StopAsync().ConfigureAwait(false);
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            // Unless somebody started it again in between: then this is the new run's folder.
            if (!IsRunning && !_wantedOn) DropDiskRing(new LimitCause(LookbackLimit.DriveFull, freeBytes, drive));
        }
        finally { _lifecycleLock.Release(); }
        BufferError?.Invoke(this, FullDiskMessage(drive));
    }

    private long WriterHeadroom(int segmentSeconds) => DiskPlan.WriterHeadroom(segmentSeconds, PlannedSegmentBytes(segmentSeconds));

    /// <summary>
    /// The disk ring against its two limits, every second: when the next segments would cross the size limit or the free-space
    /// reserve, the lookback is shortened to what fits and the oldest segments go (<see cref="ShortenDiskRing"/>); with room
    /// again for a while it grows back (<see cref="GrowDiskRing"/>). Only when not even the shortest length fits - or the
    /// space cannot be measured any more - the buffer stops. Returns true when the run is over.
    /// </summary>
    private async Task<bool> GuardDiskAsync(BufferEpoch epoch, CancellationToken token)
    {
        var rb = _settings.Current.ReplayBuffer;
        bool measured = ProbeFreeSpace(epoch.BufferDir, out long free, out string drive, out string volume);
        measured = TryOwnedCacheBytes(epoch.BufferDir, out long occupied) && measured;
        free -= ReservedOutputBytes(volume);
        int seg = Math.Max(1, epoch.Ring.SegmentSeconds);
        if (measured)
        {
            Interlocked.Exchange(ref _diskRingBytes, occupied);
            long allowance = DiskPlan.WriteAllowance(free, occupied, rb.MaxDiskMB, rb.MinimumFreeDiskMB);
            if (allowance >= WriterHeadroom(seg))
            {
                GrowDiskRing(epoch, free, drive, volume);
                return false;
            }
        }

        await _lifecycleLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (token.IsCancellationRequested || !ReferenceEquals(epoch, _epoch) || !IsRunning) return true;
            LimitCause? cause = null;
            if (measured && TryReclaimableBytes(epoch.BufferDir, volume, out long own))
            {
                cause = DiskPlan.LimitOf(free, own, rb.MaxDiskMB, rb.MinimumFreeDiskMB, drive);
                if (ShortenDiskRing(seg, free, own, cause)) return false;
            }
            CancelDebounce();
            _wantedOn = _autoRestartPending = _waitingForDisplay = false;
            await StopCoreAsync().ConfigureAwait(false);
            _storage = null;
            _storageKey = null;
            if (cause is not null) DropDiskRing(cause);
            string shortest = DurationText.Format(DurationText.MinSeconds);
            BufferError?.Invoke(this, cause switch
            {
                null => L.T("Festplattenpuffer gestoppt: Speicherplatz unbekannt.",
                            "Disk buffer stopped: space could not be measured."),
                { Reason: LookbackLimit.DiskLimit } => L.T(
                    $"Buffer gestoppt: Das Festplatten-Limit von {DiskPlan.FormatBytes(cause.Bytes)} reicht nicht einmal für {shortest} Rückblick. Limit unter Video erhöhen und den Buffer wieder einschalten.",
                    $"Buffer stopped: the disk limit of {DiskPlan.FormatBytes(cause.Bytes)} does not even hold {shortest} of lookback. Raise the limit under Video and turn the buffer back on."),
                _ => L.T(
                    $"Buffer gestoppt: Auf {drive} ist nicht einmal für {shortest} Rückblick Platz ({DiskPlan.FormatBytes(Math.Max(0, cause.Bytes))} frei, {DiskPlan.FormatBytes((long)rb.MinimumFreeDiskMB << 20)} bleiben laut Einstellung frei). Platz schaffen und den Buffer wieder einschalten.",
                    $"Buffer stopped: {drive} has no room for even {shortest} of lookback ({DiskPlan.FormatBytes(Math.Max(0, cause.Bytes))} free, {DiskPlan.FormatBytes((long)rb.MinimumFreeDiskMB << 20)} stay free by your settings). Free some space and turn the buffer back on.")
            });
            return true;
        }
        finally { _lifecycleLock.Release(); }
    }

    /// <summary>What one segment weighs on the disk: the estimate for the running source, corrected by what this run wrote.</summary>
    private long PlannedSegmentBytes(int seg)
        => DiskPlan.SegmentBytes(DiskPlan.EstimateSegmentBytes(seg, FFmpegCommandBuilder.EffectiveBitrate(_settings.Current, CurrentPlan?.Source)),
            DiskPlan.ObservedBytesPerSecond(RecentSamples(g => g.Generation == _generation, 12)), seg);

    /// <summary>
    /// Shortens the running disk ring to the longest offered length that fits and deletes what no longer belongs to it.
    /// False = not even the shortest fits, the buffer has to stop. Assumes _lifecycleLock is held.
    /// </summary>
    private bool ShortenDiskRing(int seg, long free, long own, LimitCause cause)
    {
        // A clip that is being written holds the very segments that would have to go: shortening frees nothing until it is
        // done, and doing it every second would end in a stop. The reserve covers these seconds; a drive that is really full
        // cannot wait.
        if (Volatile.Read(ref _saving) != 0 && free >= DiskPlan.LowSpaceBytes) return true;

        var rb = _settings.Current.ReplayBuffer;
        int current = EffectiveDurationSeconds;
        int seconds = DiskPlan.LongestBelow(current, seg, PlannedSegmentBytes(seg),
            DiskPlan.PlanningRoom(free, own, rb.MaxDiskMB, rb.MinimumFreeDiskMB));
        if (seconds == 0) return false;

        _diskGrowth.Reset();
        _diskCapSeconds = _lastAnnouncedCap = seconds;
        _diskLimited = true;
        _diskCause = cause;
        ApplyRingLength();
        PruneOldSegments();
        Logger.Warn($"Disk buffer: {DiskPlan.FormatBytes(free)} free on {cause.Drive}, ring {DiskPlan.FormatBytes(own)} ({cause.Reason}) - " +
                    $"lookback {DurationText.Format(current)} -> {DurationText.Format(seconds)}");
        if (_diskCutAnnounced) return true;
        _diskCutAnnounced = true;
        BufferInfo?.Invoke(this, cause.Reason == LookbackLimit.DiskLimit
            ? L.T($"Das Festplatten-Limit von {DiskPlan.FormatBytes(cause.Bytes)} ist erreicht: Der Buffer hält nur noch {DurationText.Format(seconds)} Rückblick.",
                  $"The disk limit of {DiskPlan.FormatBytes(cause.Bytes)} is reached: the buffer keeps only {DurationText.Format(seconds)} of lookback.")
            : L.T($"Auf {cause.Drive} wird der Platz knapp: Der Buffer hält nur noch {DurationText.Format(seconds)} Rückblick. Sobald wieder genug frei ist, wird der Rückblick von selbst länger.",
                  $"{cause.Drive} is running out of space: the buffer keeps only {DurationText.Format(seconds)} of lookback. It grows again by itself once enough space is free."));
        return true;
    }

    /// <summary>
    /// The way back after <see cref="ShortenDiskRing"/> or a start on a tight drive: a minute with room for a longer lookback
    /// (<see cref="GrowthWindow"/>) and the ring grows, up to the configured length. No restart, no footage lost.
    /// </summary>
    private void GrowDiskRing(BufferEpoch epoch, long free, string drive, string volume)
    {
        if (!_diskLimited || !TryReclaimableBytes(epoch.BufferDir, volume, out long own)) return;
        var rb = _settings.Current.ReplayBuffer;
        int seg = Math.Max(1, epoch.Ring.SegmentSeconds);
        int seconds = _diskGrowth.Observe(Clock(), DiskPlan.GrowTo(EffectiveDurationSeconds, RingLookbackSeconds, seg,
            PlannedSegmentBytes(seg), free, own, rb.MaxDiskMB, rb.MinimumFreeDiskMB));
        if (_diskCause is { Reason: LookbackLimit.DriveFull } cause) _diskCause = cause with { Bytes = free };
        // Not while a clip is written, and not next to a (re)start, which plans for itself; the next second is soon enough.
        if (seconds == 0 || Volatile.Read(ref _saving) != 0 || !_lifecycleLock.Wait(0)) return;
        try
        {
            if (!ReferenceEquals(epoch, _epoch) || !IsRunning) return;
            _diskGrowth.Reset();
            int current = EffectiveDurationSeconds;
            _diskCapSeconds = seconds;
            _diskLimited = seconds < RingLookbackSeconds;
            _diskCause = _diskLimited ? DiskPlan.LimitOf(free, own, rb.MaxDiskMB, rb.MinimumFreeDiskMB, drive) : null;
            _lastAnnouncedCap = _diskLimited ? seconds : -1;
            ApplyRingLength();
            Logger.Info($"Disk buffer: {DiskPlan.FormatBytes(free)} free on {drive} for {GrowthWindow.QuietTime.TotalSeconds:0} s - " +
                        $"lookback {DurationText.Format(current)} -> {DurationText.Format(EffectiveDurationSeconds)}");
        }
        finally { _lifecycleLock.Release(); }
    }

    /// <summary>
    /// After a stop for lack of space: the status says why, and the segments go at once - they are useless without a running
    /// buffer and exactly the space that is missing. What a save still reads goes when it is done (<see cref="PruneAfterSave"/>).
    /// Assumes _lifecycleLock is held.
    /// </summary>
    private void DropDiskRing(LimitCause cause)
    {
        _stopCause = cause;
        _dropDiskRing = true;
        PruneOldSegments();
        Interlocked.Exchange(ref _diskRingBytes, 0);
    }

    /// <summary>
    /// Deletes what can never be part of a clip again (see <see cref="SegmentRetention"/>) and, as a backstop,
    /// anything beyond the keep count. This is what bounds disk usage now that restarts no longer wipe the directory:
    /// the previous generation goes as soon as it is unusable instead of staying next to the current ring.
    /// </summary>
    private void PruneOldSegments()
    {
        // The RAM ring follows the same retention rules; pins protect what a running save still copies.
        if (_memory is { } mem && _currentIdentity is { } memIdentity)
        {
            var memCtx = new RetentionContext(DateTime.UtcNow, _sessionStartUtc,
                SegmentRetention.AgeWindowSeconds(_runningRing, CurrentRingPlan()),
                _generation, memIdentity, _generations, User32.IsWindow);
            mem.Prune(s => SegmentRetention.ShouldDelete(s.Generation, s.EndUtc, memCtx));
        }
        lock (_diskFilesGate) PruneDiskFiles();
    }

    // Called with _diskFilesGate held. Before selection all disk files are pinned;
    // afterwards only the files passed to the save's concat remain pinned.
    private void PruneDiskFiles()
    {
        string directory = _bufferDir;
        if (string.IsNullOrEmpty(directory) || (_saving != 0 && _diskPins is null)
            || !IsOurFolder(directory) || !SafeCacheLocation(directory)) return;
        try
        {
            var files = new DirectoryInfo(directory).EnumerateFiles("seg_*.mp4")
                .Where(fi => SegmentName.TryParse(fi.Name, out _, out _) && (fi.Attributes & FileAttributes.ReparsePoint) == 0).ToList();
            if (_dropDiskRing)
            {
                foreach (var fi in files.Where(fi => _diskPins?.Contains(fi.FullName) != true))
                    try { fi.Delete(); } catch { }
                return;
            }
            int currentGeneration = _generation;
            var open = files
                .Select(fi => (File: fi, Parsed: SegmentName.TryParse(fi.Name, out int gen, out int index), Generation: gen, Index: index))
                .Where(slot => slot.Parsed && slot.Generation == currentGeneration)
                .OrderByDescending(slot => slot.Index).Select(slot => slot.File).FirstOrDefault();
            var protectedFiles = _diskPins;
            var deleted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (_currentIdentity is { } identity)
            {
                var ctx = new RetentionContext(DateTime.UtcNow, _sessionStartUtc,
                    SegmentRetention.AgeWindowSeconds(_runningRing, CurrentRingPlan()),
                    _generation, identity, _generations, User32.IsWindow);
                foreach (var fi in files)
                {
                    if (fi == open || protectedFiles?.Contains(fi.FullName) == true) continue;
                    if (!SegmentRetention.ShouldDelete(new SegmentFileFacts(fi.Name, fi.LastWriteTimeUtc), ctx)) continue;
                    try { fi.Delete(); deleted.Add(fi.FullName); } catch { }
                }
            }

            // Keep the window we might save plus a full extra generation of slack.
            int keep = EffectiveKeep();
            foreach (var fi in files.Where(f => !deleted.Contains(f.FullName))
                                    .OrderByDescending(f => f.LastWriteTimeUtc)
                                    .Skip(keep))
            {
                if (fi == open || protectedFiles?.Contains(fi.FullName) == true) continue;
                try { fi.Delete(); } catch { }
            }
        }
        catch { }
    }

    /// <summary>
    /// True when generation <paramref name="gen"/> recorded <paramref name="id"/> (null = any): the same window+size /
    /// monitor+size and the same encoding.
    /// </summary>
    private bool IsIdentity(int gen, SegmentIdentity? id)
        => id is null || (_generations.TryGetValue(gen, out var info) && info.Identity == id);

    private RingPlan CurrentRingPlan()
    {
        var rb = _settings.Current.ReplayBuffer;
        return RingPlan.Create(EffectiveDurationSeconds, rb.SegmentDurationSeconds);
    }

    /// <summary>Keep count for prune and the size watchdog: the larger of running and configured ring.</summary>
    private int EffectiveKeep() => RingPlan.KeepFor(_runningRing, CurrentRingPlan());

    /// <summary>
    /// A save interrupted by a crash or kill leaves "Clip_*.mp4.part" / "Gif_*.gif.part" behind.
    /// Sweeps those once per cold start; off the lifecycle lock because the clips folder can be big.
    /// </summary>
    private void CleanStaleClipParts()
    {
        var clipsDir = SettingsService.ExpandPath(_settings.Current.Output.ClipsFolder);
        // The first cold start of the process removes RAM-save helper files (.wkitmp.*, gigabytes of hidden .ts) of ANY
        // age: the app is single-instance (App's session mutex) and no save of this process can have run before its first
        // start, so every such file is an orphan of a crash. Later cold starts keep the age limit - a save may be running.
        bool anyAge = !_tempSweepDone && Volatile.Read(ref _saving) == 0;
        _tempSweepDone = true;
        _ = Task.Run(() =>
        {
            try
            {
                int n = ClipOutputFiles.DeleteStaleParts(clipsDir, DateTime.UtcNow, tempsOfAnyAge: anyAge);
                if (n > 0) Logger.Info($"ReplayBuffer: removed {n} stale partial clip file(s) from '{clipsDir}'");
            }
            catch (Exception ex) { Logger.Warn("Stale partial clip cleanup failed: " + ex.Message); }
        });
    }

    private bool SafeCacheLocation(string dir)
    {
        var output = _settings.Current.Output;
        return PathRules.BufferFolderProblem(dir, PathRules.InstallDirectory) == FolderProblem.None
            && !PathRules.IsUnsafeBufferFolder(dir, output.ClipsFolder, output.ScreenshotsFolder)
            && DiskProbe.IsNoLink(dir);
    }

    private int ClearBufferDir(string dir) => IsOurFolder(dir) && SafeCacheLocation(dir)
        ? BufferFolderRules.DeleteOwnFiles(dir) : 0;

    public void Dispose()
    {
        CancelDebounce();
        _waitingForDisplay = false;   // no display change brings it back any more
        try { _disposeCts.Cancel(); } catch { }
        _watchdogCts?.Cancel();
        _ffmpeg?.Dispose();
        _concatFfmpeg?.Dispose();
        _videoPipe?.Dispose();
        _wgc?.Dispose();
        _memoryFeed?.Dispose();
        _memoryFeed = null;
        StopSuspendGuard();
        ReleaseMemory();
    }
}
