using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.Win32;
using WKI_Clipper.Models;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

/// <summary>
/// A warm restart (Alt-Tab, UAC prompt, a settings change) plans the disk ring again while the old ring still lies on the
/// drive. Its own segments must not count against it: the lookback stays what the cold start decided.
/// </summary>
public sealed class DiskRingRestartTests : IDisposable
{
    private const long GiB = 1L << 30;

    [Theory]
    [InlineData(25_000_000, 1800, 200.0, 1800)]   // WQHD, plenty of space: was 10 min after the first restart
    [InlineData(33_590_000, 1200, 200.0, 1200)]   // 3440x1440: was 10 min
    [InlineData(25_000_000, 300, 6.4, 300)]       // was 30 s
    [InlineData(25_000_000, 300, 6.0, 180)]       // was 15 s
    [InlineData(25_000_000, 300, 5.5, 60)]        // the buffer was switched off
    [InlineData(25_000_000, 300, 7.0, 300)]
    [InlineData(25_000_000, 1200, 9.5, 1200)]     // needs 4.14 of the 4.5 GiB above the reserve
    public void Restarts_keep_the_length_the_cold_start_decided(int videoBps, int configured, double freeGiB, int expected)
    {
        const int seg = 5, maxMB = 8192, reserveMB = 5120;   // the defaults
        long segBytes = DiskPlan.EstimateSegmentBytes(seg, videoBps);
        long realBytes = (long)(segBytes / DiskPlan.Overhead);
        long free = (long)(freeGiB * GiB);

        int seconds = DiskPlan.Decide(configured, seg, segBytes, DiskPlan.PlanningRoom(free, 0, maxMB, reserveMB)).EffectiveSeconds;
        Assert.Equal(expected, seconds);
        for (int restart = 0; restart < 5; restart++)
        {
            var ring = RingPlan.Create(seconds, seg);
            long onDisk = (SegmentRetention.AgeWindowSeconds(ring, ring) / seg + 1) * realBytes;
            seconds = DiskPlan.Decide(configured, seg, segBytes, DiskPlan.PlanningRoom(free - onDisk, onDisk, maxMB, reserveMB)).EffectiveSeconds;
            Assert.Equal(expected, seconds);
        }
    }

    [Fact]
    public void The_plan_honors_the_size_limit_and_the_reserve()
    {
        // Room for the ring = the smaller of the two, plus the headroom Decide subtracts again.
        Assert.Equal(DiskPlan.HeadroomBytes + 8 * GiB, DiskPlan.PlanningRoom(200 * GiB, 0, 8192, 5120));
        Assert.Equal(DiskPlan.HeadroomBytes + 8 * GiB, DiskPlan.PlanningRoom(190 * GiB, 10 * GiB, 8192, 5120));
        Assert.Equal(DiskPlan.HeadroomBytes + 3 * GiB, DiskPlan.PlanningRoom(6 * GiB, 2 * GiB, 8192, 5120));
        Assert.Equal(DiskPlan.HeadroomBytes, DiskPlan.PlanningRoom(2 * GiB, 1 * GiB, 8192, 5120));
    }

    // ---- the service with files on the disk ----

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wki_diskring_" + Guid.NewGuid().ToString("N"));
    private readonly string _rootPath = @"Software\WKI_Clipper_Tests_DiskRing_" + Guid.NewGuid().ToString("N");
    private readonly RegistryKey _root;
    private readonly BufferFolderRecord _record;
    private readonly SettingsService _settings;
    private readonly ReplayBufferService _buffer;
    private readonly DisplayTopologyCache _topology;

    public DiskRingRestartTests()
    {
        Directory.CreateDirectory(_dir);
        _root = Registry.CurrentUser.CreateSubKey(_rootPath);
        _record = new BufferFolderRecord(_root);
        _settings = new SettingsService(_dir);
        var s = _settings.Current;
        s.Output.BufferFolder = Path.Combine(_dir, "buffer");
        s.Output.ClipsFolder = Path.Combine(_dir, "clips");
        s.Output.ScreenshotsFolder = Path.Combine(_dir, "shots");
        s.Capture.Mode = CaptureMode.Monitor;
        s.Video.Codec = "h264_amf";
        s.Video.Quality = QualityPreset.Custom;
        s.Video.Bitrate = 2_000_000;                 // 30 minutes = about 614 MB
        s.ReplayBuffer.StorageMode = BufferStorageMode.Disk;
        s.ReplayBuffer.SegmentDurationSeconds = 5;
        s.ReplayBuffer.DurationSeconds = 1800;
        s.ReplayBuffer.MaxDiskMB = 768;
        s.ReplayBuffer.MinimumFreeDiskMB = 1024;
        var topology = TestDisplays.Topology(TestDisplays.Lg());
        _topology = new DisplayTopologyCache(() => topology, () => topology.Fingerprint);
        _buffer = new ReplayBufferService(_settings, _record) { Topology = _topology };
        Directory.CreateDirectory(s.Output.BufferFolder);
        Set("_bufferDir", s.Output.BufferFolder);
    }

    public void Dispose()
    {
        _buffer.Dispose();
        _root.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(_rootPath, throwOnMissingSubKey: false);
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private void Set(string field, object? value)
        => typeof(ReplayBufferService).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(_buffer, value);

    private bool DecideDiskPlan()
        => (bool)typeof(ReplayBufferService).GetMethod("DecideDiskPlan", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(_buffer, new object[] { CaptureTargetResolver.Resolve(_settings.Current.Capture, _settings.Current, _topology) })!;

    private static void FillRing(string dir, int files)
    {
        for (int i = 0; i < files; i++)
        {
            using var fs = File.Create(Path.Combine(dir, $"seg_0_{i:00}.mp4"));
            fs.SetLength((long)(5 * 2.384e6 / 8));
        }
    }

    [Fact]
    public void A_full_ring_on_the_drive_does_not_shorten_the_next_run()
    {
        Assert.True(DecideDiskPlan());
        Assert.Equal(1800, _buffer.EffectiveDurationSeconds);

        FillRing(_settings.Current.Output.BufferFolder, 369);   // the ring of 30 minutes, about 524 MB

        Assert.True(DecideDiskPlan());
        Assert.Equal(1800, _buffer.EffectiveDurationSeconds);
        Assert.False(_buffer.DiskLimited);
        // The settings page reads the same plan.
        Assert.False(_buffer.Forecast(1800).Decision.Shortened);
        Assert.Null(_buffer.Forecast(1800).Limit);
    }

    [Fact]
    public void An_old_buffer_folder_on_another_drive_is_no_free_space_here()
    {
        string here = _settings.Current.Output.BufferFolder;
        Assert.True(DiskProbe.TryGetFreeSpace(here, out _, out _, out string volume));
        string old = Path.Combine(_dir, "old");
        Directory.CreateDirectory(old);
        FillRing(old, 10);
        FillRing(here, 4);
        _record.AddCreated(old);
        _record.AddPending(old);
        long one = new FileInfo(Path.Combine(here, "seg_0_00.mp4")).Length;

        // Emptied in the background: on this volume its bytes come back to the ring, on another one they do not.
        Assert.Equal(14 * one, Reclaimable(volume));
        Assert.Equal(4 * one, Reclaimable(@"\\?\Volume{00000000-0000-0000-0000-000000000000}\"));

        long Reclaimable(string vol)
        {
            var args = new object?[] { here, vol, 0L };
            Assert.True((bool)typeof(ReplayBufferService).GetMethod("TryReclaimableBytes", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(_buffer, args)!);
            return (long)args[2]!;
        }
    }
}
