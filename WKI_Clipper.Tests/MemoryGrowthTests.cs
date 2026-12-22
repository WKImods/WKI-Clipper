using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using Microsoft.Win32;
using WKI_Clipper.Models;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

/// <summary>The rules that let a shortened ring grow again, without a service.</summary>
public sealed class MemoryGrowthRulesTests
{
    private const long MB = 1L << 20;
    private const long GB = 1L << 30;
    private const int Video = 25_000_000;
    private const long Limit = 2048 * MB;
    private static long Need(int seconds) => BufferStoragePlanner.EstimateRingBytes(seconds, 5, Video, 1);

    /// <summary>What a ring cut to 15 s may grow to with this much free RAM on a 48 GB machine (floor 3 GB).</summary>
    private static int GrowTo(double freeGB, int ceiling = 300, int current = 15)
        => BufferStoragePlanner.GrowTo(current, Need(current), ceiling, Limit, Need(current),
            new RamStatus(48 * GB, (long)(freeGB * GB)), 5, Video, 1);

    [Fact]
    public void It_grows_to_the_longest_length_that_leaves_floor_and_reserve_free()
    {
        Assert.Equal(300, GrowTo(20));
        Assert.Equal(0, GrowTo(3.0));     // at the floor
        Assert.Equal(0, GrowTo(3.9));     // above it, but the reserve is not there
        int step = GrowTo(4.7);           // 0.7 GB to spare: not 5 minutes, but more than 15 s
        Assert.InRange(step, 60, 180);
        Assert.True(Need(step) - Need(15) <= (long)(0.7 * GB) + MB);
    }

    [Fact]
    public void It_never_passes_the_ceiling_and_never_shrinks()
    {
        Assert.Equal(60, GrowTo(40, ceiling: 60));
        Assert.Equal(75, GrowTo(40, ceiling: 75));   // a game's own length need not be an offered one
        Assert.Equal(0, BufferStoragePlanner.GrowTo(300, Limit, 300, Limit, Need(300), new RamStatus(48 * GB, 40 * GB), 5, Video, 1));
    }

    [Fact]
    public void A_budget_cut_that_kept_the_whole_length_gets_its_budget_back()
        => Assert.Equal(300, BufferStoragePlanner.GrowTo(300, Need(300), 300, Limit, Need(300), new RamStatus(48 * GB, 40 * GB), 5, Video, 1));

    [Fact]
    public void What_a_grown_ring_fills_never_reaches_the_floor_again()
    {
        for (double free = 3; free < 12; free += 0.05)
        {
            int to = GrowTo(free);
            if (to == 0) continue;
            long left = (long)(free * GB) - (Need(to) - Need(15));
            Assert.True(left >= BufferStoragePlanner.SafetyFloorBytes(48 * GB) + BufferStoragePlanner.GrowReserveBytes, $"{free:0.00} GB -> {to} s");
        }
    }

    [Fact]
    public void Growth_waits_for_a_minute_without_interruption_and_takes_the_smallest_offer_of_it()
    {
        var w = new GrowthWindow();
        var t = new DateTime(2026, 12, 22, 20, 0, 0, DateTimeKind.Utc);
        Assert.Equal(0, w.Observe(t, 300));
        Assert.Equal(0, w.Observe(t.AddSeconds(59), 300));
        Assert.Equal(300, w.Observe(t.AddSeconds(60), 300));

        w.Reset();                                                   // grown or cut: the minute starts over
        Assert.Equal(0, w.Observe(t.AddSeconds(61), 300));
        Assert.Equal(0, w.Observe(t.AddSeconds(100), 0));            // not possible in between: starts over
        Assert.Equal(0, w.Observe(t.AddSeconds(103), 300));
        Assert.Equal(0, w.Observe(t.AddSeconds(130), 60));
        Assert.Equal(60, w.Observe(t.AddSeconds(163), 300));         // 300 s were not possible for the whole minute
    }
}

/// <summary>
/// The guard of the running RAM ring against a machine whose free RAM is played in: a game that starts, loads and ends.
/// The ring really records (small segments), the RAM and the clock are fakes.
/// </summary>
public sealed class MemoryGrowthServiceTests : IDisposable
{
    private const long GB = 1L << 30;
    private const int Tick = 5;   // one segment per tick
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wki_grow_" + Guid.NewGuid().ToString("N"));
    private readonly string _rootPath = @"Software\WKI_Clipper_Tests_Grow_" + Guid.NewGuid().ToString("N");
    private readonly RegistryKey _root;
    private readonly SettingsService _settings;
    private readonly ReplayBufferService _buffer;
    private readonly List<string> _toasts = new();
    private readonly List<(int At, int Seconds)> _changes = new();
    private readonly MemorySegmentStore _store;
    private readonly MemoryGenerationWriter _writer;
    private readonly byte[] _segment;
    private DateTime _now = new(2026, 12, 22, 20, 0, 0, DateTimeKind.Utc);
    private int _elapsed;
    private long _pts;
    private double _freeWithoutRing = 20;   // GB

    public MemoryGrowthServiceTests()
    {
        Directory.CreateDirectory(_dir);
        _root = Registry.CurrentUser.CreateSubKey(_rootPath);
        _settings = new SettingsService(_dir);
        var s = _settings.Current;
        s.Output.BufferFolder = Path.Combine(_dir, "buffer");
        s.Output.ClipsFolder = Path.Combine(_dir, "clips");
        s.Output.ScreenshotsFolder = Path.Combine(_dir, "shots");
        s.Audio.RecordSystemSound = false;
        s.Audio.RecordMicrophone = false;
        s.Video.Codec = "h264_amf";
        s.Video.Quality = QualityPreset.Custom;
        s.Video.Bitrate = 2_000_000;   // a ring small enough to really fill
        s.ReplayBuffer.StorageMode = BufferStorageMode.Memory;
        s.ReplayBuffer.DurationSeconds = 300;
        s.ReplayBuffer.SegmentDurationSeconds = Tick;
        _segment = new byte[Tick * 2_000_000 / 8];
        _store = new MemorySegmentStore(1, clock: () => _now);
        _buffer = new ReplayBufferService(_settings, new BufferFolderRecord(_root))
        {
            ReadRam = () => new RamStatus(48 * GB, (long)(_freeWithoutRing * GB) - _store.BytesInUse),
            Clock = () => _now
        };
        _buffer.BufferInfo += (_, m) => _toasts.Add(m);
        Set("_memory", _store);
        var d = Decide(coldStart: true);
        Assert.Equal(BufferStorageKind.Memory, d.Kind);
        Assert.False(d.Shortened);
        PublishRun();
        _writer = _store.OpenWriter(0);
    }

    public void Dispose()
    {
        _buffer.Dispose();
        _root.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(_rootPath, throwOnMissingSubKey: false);
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static FieldInfo Field(string name) => typeof(ReplayBufferService).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!;
    private void Set(string field, object? value) => Field(field).SetValue(_buffer, value);
    private T Get<T>(string field) => (T)Field(field).GetValue(_buffer)!;
    private object? Call(string method, params object[] args)
        => typeof(ReplayBufferService).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(_buffer, args);
    private StorageDecision Decide(bool coldStart) => (StorageDecision)Call("DecideStorage", coldStart)!;

    /// <summary>What StartCore publishes for a run: its ring, the epoch and the age limit of the store.</summary>
    private void PublishRun()
    {
        var ring = (RingPlan)Call("CurrentRingPlan")!;
        Set("_runningRing", ring);
        Set("_epoch", new BufferEpoch(ring, new SegmentIdentity("mon", "h264"), 0, _dir, _store));
        _store.SetAgeLimit(TimeSpan.FromSeconds(SegmentRetention.AgeWindowSeconds(ring, ring)));
    }

    /// <summary>Records and guards for <paramref name="seconds"/> with this much RAM free (the ring itself not counted).</summary>
    private void Run(int seconds, double freeGB)
    {
        _freeWithoutRing = freeGB;
        for (int i = 0; i < seconds; i += Tick)
        {
            _now = _now.AddSeconds(Tick);
            _elapsed += Tick;
            _writer.SegmentStarted(_pts, Array.Empty<byte>(), true);
            _writer.Append(_segment);
            _pts += Tick * MpegTs.ClockRate;
            _writer.SegmentEnded(_pts);
            int before = _buffer.EffectiveDurationSeconds;
            Call("GuardMemory");
            if (_buffer.EffectiveDurationSeconds != before) _changes.Add((_elapsed, _buffer.EffectiveDurationSeconds));
        }
    }

    [Fact]
    public void A_game_that_loads_plays_and_ends_shortens_once_and_grows_back_once()
    {
        Run(400, 20);                  // desktop: the ring fills up
        Assert.Equal(300, _buffer.Status.PossibleSeconds);
        Assert.True(_store.BytesInUse > 80L << 20);

        Run(60, 2.5);                  // the game loads: below the 3 GB floor
        Assert.Equal(15, _buffer.EffectiveDurationSeconds);
        Assert.Equal(LookbackLimit.LowRam, _buffer.Status.Reason);
        Run(1800, 3.6);                // it plays: above the floor, but not enough to give the ring its memory back
        Assert.Equal(15, _buffer.EffectiveDurationSeconds);

        Run(55, 20);                   // it ended
        Assert.Equal(15, _buffer.EffectiveDurationSeconds);
        Run(20, 20);
        Assert.Equal(300, _buffer.EffectiveDurationSeconds);
        Assert.Equal(new BufferStatus(false, 300, 300, 0, LookbackLimit.None, 0, ""), _buffer.Status);
        Assert.False(_buffer.MemoryLimited);
        Assert.Equal(2048L << 20, _store.BudgetBytes);   // the limit of the settings, not more

        Run(400, 20);                  // and it really holds five minutes again
        Assert.Equal(300, Seconds());
        Assert.Equal(2, _changes.Count);
        Assert.Single(_toasts);
        Assert.DoesNotContain("—", _toasts[0]);
    }

    private double Seconds()
    {
        double sum = 0;
        foreach (var s in _store.Snapshot()) sum += s.Duration.TotalSeconds;
        return Math.Min(300, sum);
    }

    [Fact]
    public void Load_spikes_every_forty_seconds_never_make_the_ring_pump()
    {
        Run(300, 20);
        for (int i = 0; i < 12; i++)
        {
            Run(10, 2.5);
            Run(40, 20);
        }
        Assert.Equal(new[] { 15 }, _changes.ConvertAll(c => c.Seconds));
        Assert.Single(_toasts);
        Run(75, 20);
        Assert.Equal(300, _buffer.EffectiveDurationSeconds);
    }

    [Fact]
    public void A_slow_leak_and_slow_recovery_move_in_one_direction_each()
    {
        Run(300, 6);
        for (double free = 6; free > 2.6; free -= 0.05) Run(15, free);
        int cuts = _changes.Count;
        for (double free = 2.6; free < 6; free += 0.05) Run(15, free);
        Run(120, 6);

        Assert.Equal(300, _buffer.EffectiveDurationSeconds);
        for (int i = 1; i < cuts; i++) Assert.True(_changes[i].Seconds < _changes[i - 1].Seconds);
        for (int i = cuts + 1; i < _changes.Count; i++)
        {
            Assert.True(_changes[i].Seconds > _changes[i - 1].Seconds);
            Assert.True(_changes[i].At - _changes[i - 1].At >= 60);
        }
    }

    [Fact]
    public void A_warm_restart_while_shortened_still_grows_and_the_running_ring_follows()
    {
        Run(300, 20);
        Run(15, 2.5);
        Assert.Equal(15, _buffer.EffectiveDurationSeconds);
        Decide(coldStart: false);   // Alt-Tab while the game holds the RAM: the run starts with a 15 s ring
        PublishRun();
        Assert.Equal(RingPlan.Create(15, 5), Get<RingPlan>("_runningRing"));

        Run(75, 20);

        // No restart needed: a save picks from the epoch's ring, the store keeps the longer age.
        Assert.Equal(RingPlan.Create(300, 5), Get<RingPlan>("_runningRing"));
        Assert.Equal(RingPlan.Create(300, 5), Get<BufferEpoch>("_epoch").Ring);
        Run(300, 20);
        Assert.Equal(300, Seconds());
    }

    [Fact]
    public void It_does_not_grow_while_a_clip_is_saved_or_the_buffer_restarts()
    {
        Run(300, 20);
        Run(15, 2.5);
        Set("_saving", 1);
        Run(120, 20);
        Assert.Equal(15, _buffer.EffectiveDurationSeconds);
        Set("_saving", 0);
        var gate = Get<SemaphoreSlim>("_lifecycleLock");
        gate.Wait();
        try
        {
            Run(5, 20);
            Assert.Equal(15, _buffer.EffectiveDurationSeconds);
        }
        finally { gate.Release(); }
        Run(5, 20);
        Assert.Equal(300, _buffer.EffectiveDurationSeconds);
    }

    [Fact]
    public void It_never_grows_past_the_ram_limit_of_the_settings()
    {
        _settings.Current.ReplayBuffer.DurationSeconds = 1800;
        _settings.Current.ReplayBuffer.MaxMemoryMB = 256;
        var d = Decide(coldStart: false);
        Assert.True(d.Shortened);
        PublishRun();
        int ceiling = _buffer.EffectiveDurationSeconds;
        Assert.Equal(LookbackLimit.RamLimit, _buffer.Status.Reason);

        Run(300, 20);
        Run(15, 2.5);
        Assert.Equal(15, _buffer.EffectiveDurationSeconds);
        Run(600, 40);

        Assert.Equal(ceiling, _buffer.EffectiveDurationSeconds);
        Assert.Equal(256L << 20, _store.BudgetBytes);
        Assert.Equal(new BufferStatus(false, 1800, ceiling, 0, LookbackLimit.RamLimit, 256L << 20, ""), _buffer.Status);
    }

    [Fact]
    public void A_full_recovery_clears_the_reminder_that_sends_automatic_to_the_disk()
    {
        var record = new BufferFolderRecord(_root);
        Run(300, 20);
        Run(15, 2.5);
        Assert.NotNull(record.ReadLowMemory());
        Run(45, 20);
        Assert.NotNull(record.ReadLowMemory());   // not yet: the app may be closed while the RAM is still short
        Run(30, 20);
        Assert.Equal(300, _buffer.EffectiveDurationSeconds);
        Assert.Null(record.ReadLowMemory());
    }

    [Fact]
    public void A_shorter_length_chosen_meanwhile_is_the_new_goal()
    {
        Run(300, 20);
        Run(15, 2.5);
        _settings.Current.ReplayBuffer.DurationSeconds = 60;
        Run(75, 20);
        Assert.Equal(60, _buffer.EffectiveDurationSeconds);
        Assert.False(_buffer.MemoryLimited);
    }
}
