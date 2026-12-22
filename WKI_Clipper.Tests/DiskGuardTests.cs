using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using WKI_Clipper.Models;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

/// <summary>
/// The disk ring on a drive that fills up while it records: it gives space back and goes on with a shorter lookback, grows
/// again when there is room, and only stops - leaving nothing behind - when not even the shortest length fits.
/// </summary>
public sealed class DiskGuardTests : IDisposable
{
    private const long MB = 1L << 20;
    private const long GB = 1L << 30;
    private const int Reserve = 5120;
    private const string Volume = @"\\?\Volume{test}\";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wki_diskguard_" + Guid.NewGuid().ToString("N"));
    private readonly string _bufferDir;
    private readonly string _rootPath = @"Software\WKI_Clipper_Tests_DiskGuard_" + Guid.NewGuid().ToString("N");
    private readonly RegistryKey _root;
    private readonly SettingsService _settings;
    private readonly ReplayBufferService _buffer;
    private readonly ConcurrentQueue<string> _errors = new();
    private readonly ConcurrentQueue<string> _infos = new();
    private readonly string? _ffmpeg = FFmpegTestSupport.Find();
    private DateTime _now = new(2026, 12, 22, 20, 0, 0, DateTimeKind.Utc);
    private long _freeWithoutRing = 100 * GB;

    public DiskGuardTests()
    {
        _bufferDir = Path.Combine(_dir, "buffer");
        Directory.CreateDirectory(_bufferDir);
        _root = Registry.CurrentUser.CreateSubKey(_rootPath);
        var record = new BufferFolderRecord(_root);
        record.AddCreated(_bufferDir);   // our own folder: only there anything is deleted
        _settings = new SettingsService(_dir);
        var s = _settings.Current;
        s.Output.BufferFolder = _bufferDir;
        s.Output.ClipsFolder = Path.Combine(_dir, "clips");
        s.Output.ScreenshotsFolder = Path.Combine(_dir, "shots");
        s.Capture.Mode = CaptureMode.Monitor;
        s.Video.Codec = "h264_amf";
        s.Video.Quality = QualityPreset.Custom;
        s.Video.Bitrate = 2_000_000;
        s.ReplayBuffer.StorageMode = BufferStorageMode.Disk;
        s.ReplayBuffer.SegmentDurationSeconds = 5;
        s.ReplayBuffer.DurationSeconds = 300;
        s.ReplayBuffer.MaxDiskMB = 8192;
        s.ReplayBuffer.MinimumFreeDiskMB = Reserve;
        var topology = TestDisplays.Topology(TestDisplays.Lg());
        _buffer = new ReplayBufferService(_settings, record)
        {
            Topology = new DisplayTopologyCache(() => topology, () => topology.Fingerprint),
            InputDesktopAvailable = () => true,
            Clock = () => _now,
            ProbeFreeSpace = (string folder, out long free, out string drive, out string volume) =>
            {
                free = _freeWithoutRing - DiskProbe.OwnSegmentBytes(_bufferDir);
                drive = "X:";
                volume = Volume;
                return true;
            }
        };
        _buffer.BufferError += (_, m) => _errors.Enqueue(m);
        _buffer.BufferInfo += (_, m) => _infos.Enqueue(m);
    }

    public void Dispose()
    {
        _buffer.Dispose();
        _root.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(_rootPath, throwOnMissingSubKey: false);
        for (int i = 0; i < 20; i++)
        {
            try { Directory.Delete(_dir, recursive: true); return; }
            catch { Thread.Sleep(50); }
        }
    }

    private static FieldInfo Field(string name) => typeof(ReplayBufferService).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!;
    private void Set(string field, object? value) => Field(field).SetValue(_buffer, value);
    private T Get<T>(string field) => (T)Field(field).GetValue(_buffer)!;

    private string Seg(int index) => Path.Combine(_bufferDir, $"seg_0_{index:00}.mp4");
    private int Segments => Directory.GetFiles(_bufferDir, "seg_*.mp4").Length;

    /// <summary>A run that records to disk with a full five-minute ring (69 segments, about 98 MB) and a file of the user's.</summary>
    private void RecordFiveMinutes()
    {
        const int count = 69;
        var end = DateTime.UtcNow;
        for (int i = 0; i < count; i++)
        {
            using (var fs = File.Create(Seg(i))) fs.SetLength((long)(5 * 2.384e6 / 8));
            File.SetLastWriteTimeUtc(Seg(i), end.AddSeconds(-5 * (count - 1 - i)));
        }
        File.WriteAllText(Path.Combine(_bufferDir, "holiday.mp4"), "mine");

        var standIn = new FFmpegService(_ffmpeg);
        standIn.Start("-hide_banner -loglevel error -re -f lavfi -i anullsrc -t 120 -f null -");
        var id = new SegmentIdentity("mon:x:1x1", "h264_amf|60|Native|0|dda|EncoderDefault");
        Set("_ffmpeg", standIn);
        Set("_bufferDir", _bufferDir);
        Set("_generation", 0);
        Set("_wantedOn", true);
        Set("_currentIdentity", id);
        Set("_sessionStartUtc", end.AddHours(-1));
        Set("_diskCapSeconds", 300);
        Set("_runningRing", RingPlan.Create(300, 5));
        Set("_epoch", new BufferEpoch(RingPlan.Create(300, 5), id, 0, _bufferDir));
        Get<ConcurrentDictionary<int, GenerationInfo>>("_generations")[0] = new GenerationInfo(0, id, "LG", end.AddHours(-1), null);
        Assert.True(_buffer.IsRunning);
    }

    /// <summary>One tick of the maintenance loop; true = it ended the run.</summary>
    private async Task<bool> Guard(int seconds = 1)
    {
        for (int i = 0; i < seconds; i++)
        {
            _now = _now.AddSeconds(1);
            bool ended = await (Task<bool>)typeof(ReplayBufferService).GetMethod("GuardDiskAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(_buffer, new object[] { Get<BufferEpoch>("_epoch"), CancellationToken.None })!;
            if (ended) return true;
        }
        return false;
    }

    /// <summary>Another program leaves this much above the reserve, our ring counted as free.</summary>
    private void SpaceAboveReserve(long megabytes) => _freeWithoutRing = (Reserve + megabytes) * MB;

    [Fact]
    public async Task A_drive_that_fills_up_shortens_the_lookback_and_the_buffer_goes_on()
    {
        if (_ffmpeg is null) return;
        RecordFiveMinutes();
        SpaceAboveReserve(102);   // a game download: the ring holds 98 of these 102 MB

        Assert.False(await Guard());

        Assert.True(_buffer.IsRunning);
        // 60 s need 27 segments x 1.56 MB = 42 MB, 180 s 80 MB, 300 s 117 MB: the longest that fits.
        Assert.Equal(180, _buffer.EffectiveDurationSeconds);
        Assert.True(_buffer.DiskLimited);
        Assert.InRange(Segments, 36, 46);                                   // the oldest segments are gone at once
        Assert.True(File.Exists(Seg(68)));
        Assert.True(File.Exists(Path.Combine(_bufferDir, "holiday.mp4")));
        Assert.Equal(RingPlan.Create(180, 5), Get<BufferEpoch>("_epoch").Ring);
        var status = _buffer.Status;
        Assert.Equal((LookbackLimit.DriveFull, "X:", 180), (status.Reason, status.Drive, status.PossibleSeconds));
        Assert.Contains("X:", Assert.Single(_infos));
        Assert.Empty(_errors);

        Assert.False(await Guard(5));   // enough space now: it stays there
        Assert.Equal(180, _buffer.EffectiveDurationSeconds);
        Assert.Single(_infos);
    }

    [Fact]
    public async Task It_grows_back_after_a_minute_with_enough_space_and_not_before()
    {
        if (_ffmpeg is null) return;
        RecordFiveMinutes();
        SpaceAboveReserve(102);
        await Guard();

        SpaceAboveReserve(700);       // back above the reserve, but a grown ring would sit right at it again
        await Guard(120);
        Assert.Equal(180, _buffer.EffectiveDurationSeconds);

        SpaceAboveReserve(20_000);    // the download was deleted
        await Guard(60);
        Assert.Equal(180, _buffer.EffectiveDurationSeconds);
        await Guard(2);
        Assert.Equal(300, _buffer.EffectiveDurationSeconds);
        Assert.False(_buffer.DiskLimited);
        Assert.Equal(LookbackLimit.None, _buffer.Status.Reason);
        Assert.Equal(RingPlan.Create(300, 5), Get<BufferEpoch>("_epoch").Ring);
        Assert.Single(_infos);

        SpaceAboveReserve(50);        // and the next squeeze is handled again, without another toast
        await Guard();
        Assert.Equal(60, _buffer.EffectiveDurationSeconds);
        Assert.Single(_infos);
    }

    [Fact]
    public async Task Without_room_for_fifteen_seconds_it_stops_and_takes_its_segments_along()
    {
        if (_ffmpeg is null) return;
        RecordFiveMinutes();
        SpaceAboveReserve(20);        // 15 s need 18 segments = 28 MB

        Assert.True(await Guard());

        Assert.False(_buffer.IsRunning);
        Assert.Equal(0, Segments);
        Assert.True(File.Exists(Path.Combine(_bufferDir, "holiday.mp4")));
        var message = Assert.Single(_errors);
        Assert.Contains("X:", message);
        Assert.Contains("15 s", message);
        var status = _buffer.Status;
        Assert.Equal((false, 0, LookbackLimit.DriveFull, "X:"), (status.Running, status.PossibleSeconds, status.Reason, status.Drive));

        // It stays off: a buffer that comes and goes with a full drive helps nobody.
        SpaceAboveReserve(20_000);
        _buffer.RequestRestart();
        _buffer.RequestRevive();
        await Task.Delay(600);
        Assert.False(_buffer.IsRunning);
    }

    [Fact]
    public async Task Segments_a_save_still_reads_are_deleted_only_after_it()
    {
        if (_ffmpeg is null) return;
        RecordFiveMinutes();
        Set("_saving", 1);
        Set("_diskPins", new HashSet<string>(new[] { Seg(60), Seg(61) }, StringComparer.OrdinalIgnoreCase));
        _freeWithoutRing = 200 * MB;   // about 100 MB left on the drive

        Assert.True(await Guard());
        Assert.Equal(new[] { Seg(60), Seg(61) }, Directory.GetFiles(_bufferDir, "seg_*.mp4").Order());

        EndSave();
        Assert.Equal(0, Segments);
        Assert.True(File.Exists(Path.Combine(_bufferDir, "holiday.mp4")));
    }

    /// <summary>What a save does when it is done: lets go of its segments, then prunes.</summary>
    private void EndSave()
    {
        foreach (var step in new[] { "ReleaseSave", "PruneOldSegments" })
            typeof(ReplayBufferService).GetMethod(step, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(_buffer, null);
    }

    [Fact]
    public async Task While_a_save_holds_the_ring_the_guard_waits_and_shortens_after_it()
    {
        if (_ffmpeg is null) return;
        RecordFiveMinutes();
        Set("_saving", 1);
        Set("_diskPins", Enumerable.Range(0, 69).Select(Seg).ToHashSet(StringComparer.OrdinalIgnoreCase));
        SpaceAboveReserve(102);

        Assert.False(await Guard(20));   // nothing could be freed: no cascade down to a stop
        Assert.True(_buffer.IsRunning);
        Assert.Equal(300, _buffer.EffectiveDurationSeconds);
        Assert.Equal(69, Segments);

        EndSave();
        Assert.False(await Guard(3));
        Assert.Equal(180, _buffer.EffectiveDurationSeconds);
        Assert.InRange(Segments, 36, 46);
    }

    [Fact]
    public async Task A_save_is_no_excuse_on_a_drive_that_is_really_full()
    {
        if (_ffmpeg is null) return;
        RecordFiveMinutes();
        Set("_saving", 1);
        Set("_diskPins", Enumerable.Range(0, 69).Select(Seg).ToHashSet(StringComparer.OrdinalIgnoreCase));
        // Less would fit once the save lets go (490 + 98 - 500 MB), but 490 MB free is no time to wait.
        _settings.Current.ReplayBuffer.MinimumFreeDiskMB = 500;
        _freeWithoutRing = 490 * MB + DiskProbe.OwnSegmentBytes(_bufferDir);
        Assert.True(await Guard(10));   // step by step, a second each
        Assert.False(_buffer.IsRunning);
    }

    /// <summary>
    /// Minutes of recording in seconds of test time, looked at right before each segment is complete: that is when the ring
    /// weighs most, the open segment counts too. Prune and guard run as in the maintenance loop. Returns every length change.
    /// </summary>
    private async Task<List<int>> Record(int minutes, int seg, long bytesPerSegment)
    {
        var changes = new List<int>();
        int length = _buffer.EffectiveDurationSeconds;
        for (int step = 0; step < minutes * 60 / seg; step++)
        {
            using (var fs = File.Create(Seg(step))) fs.SetLength(bytesPerSegment);
            var now = DateTime.UtcNow;
            for (int i = 0; i <= step; i++)
                if (File.Exists(Seg(i))) File.SetLastWriteTimeUtc(Seg(i), now.AddSeconds(i == step ? 0 : 1 - (step - i) * seg));
            typeof(ReplayBufferService).GetMethod("PruneOldSegments", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(_buffer, null);
            if (await Guard(seg)) { changes.Add(0); return changes; }
            if (_buffer.EffectiveDurationSeconds == length) continue;
            changes.Add(length = _buffer.EffectiveDurationSeconds);
        }
        return changes;
    }

    /// <summary>
    /// The plan and the guard must agree about the last megabytes: a length the plan just allows would otherwise be cut as
    /// soon as the ring is full, grow back a minute later and be cut again - deleting footage forever.
    /// </summary>
    [Theory]
    [InlineData(5, 60, false)]
    [InlineData(5, 300, false)]
    [InlineData(5, 300, true)]
    [InlineData(10, 60, false)]
    [InlineData(10, 60, true)]
    [InlineData(15, 60, false)]
    [InlineData(30, 60, false)]
    [InlineData(30, 300, false)]
    [InlineData(30, 300, true)]
    public async Task A_ring_filled_up_to_the_edge_of_the_plan_keeps_its_length(int seg, int length, bool reserveIsTheEdge)
    {
        if (_ffmpeg is null) return;
        // The heaviest recording a plan allows for: 105 % of what is measured is what it plans with (see SegmentBytes).
        long real = (long)(DiskPlan.EstimateSegmentBytes(seg, 2_000_000) / 1.05);
        _settings.Current.ReplayBuffer.DurationSeconds = length;
        _settings.Current.ReplayBuffer.SegmentDurationSeconds = seg;
        RecordFiveMinutes();
        foreach (var f in Directory.GetFiles(_bufferDir, "seg_*.mp4")) File.Delete(f);
        Set("_diskCapSeconds", length);
        Set("_runningRing", RingPlan.Create(length, seg));
        Set("_epoch", Get<BufferEpoch>("_epoch") with { Ring = RingPlan.Create(length, seg) });

        // The tightest edge at which the plan still allows the length, to the megabyte.
        void Edge(long mb)
        {
            if (reserveIsTheEdge) SpaceAboveReserve(mb);
            else _settings.Current.ReplayBuffer.MaxDiskMB = (int)mb;
        }
        long edge = 1;
        for (Edge(edge); _buffer.Forecast(length).Decision.EffectiveSeconds < length; Edge(++edge)) { }

        Assert.Empty(await Record(12, seg, real));
        Assert.Equal(length, _buffer.EffectiveDurationSeconds);
        Assert.Empty(_infos);
    }

    [Fact]
    public void Growing_needs_a_gigabyte_above_the_reserve_but_no_distance_to_the_size_limit()
    {
        const long seg = 16 * MB;   // 300 s = 75 segments = 1200 MB, 180 s = 51 = 816 MB
        int Grow(long free, long own, int maxMB, int current = 60) => DiskPlan.GrowTo(current, 300, 5, seg, free, own, maxMB, Reserve);

        Assert.Equal(300, Grow(100 * GB, 0, 1200));                                // exactly the limit: it does not move
        Assert.Equal(180, Grow(100 * GB, 0, 1199));
        Assert.Equal(300, Grow((Reserve + 1200 + 1024) * MB, 0, 8192));
        Assert.Equal(180, Grow((Reserve + 1200 + 1023) * MB, 0, 8192));
        Assert.Equal(300, Grow((Reserve + 1200 + 1024 - 400) * MB, 400 * MB, 8192));   // our own segments count as free
        Assert.Equal(0, Grow((Reserve + 1000) * MB, 0, 8192));
        Assert.Equal(0, Grow(100 * GB, 0, 8192, current: 300));
    }
}
