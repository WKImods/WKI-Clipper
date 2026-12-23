using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Microsoft.Win32;
using WKI_Clipper.Models;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

/// <summary>
/// "Automatic" against a short RAM and a short disk: when the disk cannot hold the whole length, the storage that holds
/// more of it wins - before, a RAM cut sent the next start to a full drive with 15 s, next to 40 GB of free RAM.
/// </summary>
public sealed class AutoStorageChoiceTests : IDisposable
{
    private const long MB = 1L << 20;
    private const long GB = 1L << 30;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wki_auto_" + Guid.NewGuid().ToString("N"));
    private readonly string _rootPath = @"Software\WKI_Clipper_Tests_Auto_" + Guid.NewGuid().ToString("N");
    private readonly RegistryKey _root;
    private readonly BufferFolderRecord _record;
    private readonly SettingsService _settings;
    private readonly ReplayBufferService _buffer;
    private readonly List<string> _infos = new();
    private RamStatus _ram = new(48 * GB, 40 * GB);
    private long? _freeDisk = 500 * GB;

    public AutoStorageChoiceTests()
    {
        Directory.CreateDirectory(_dir);
        _root = Registry.CurrentUser.CreateSubKey(_rootPath);
        _record = new BufferFolderRecord(_root);
        _settings = new SettingsService(_dir);
        var s = _settings.Current;
        s.Output.BufferFolder = Path.Combine(_dir, "buffer");
        s.Output.ClipsFolder = Path.Combine(_dir, "clips");
        s.Output.ScreenshotsFolder = Path.Combine(_dir, "shots");
        s.Audio.RecordSystemSound = false;
        s.Audio.RecordMicrophone = false;
        s.Capture.Mode = CaptureMode.Monitor;
        s.Video.Codec = "h264_amf";
        s.Video.Quality = QualityPreset.Custom;
        s.Video.Bitrate = 25_000_000;
        s.ReplayBuffer.SegmentDurationSeconds = 5;
        s.ReplayBuffer.DurationSeconds = 300;   // 1.2 GB in RAM, 1.2 GB on disk
        s.ReplayBuffer.StorageMode = BufferStorageMode.Auto;
        var topology = TestDisplays.Topology(TestDisplays.Lg());
        _buffer = new ReplayBufferService(_settings, _record)
        {
            Topology = new DisplayTopologyCache(() => topology, () => topology.Fingerprint),
            ReadRam = () => _ram,
            ProbeFreeSpace = (string folder, out long free, out string drive, out string volume) =>
            {
                free = _freeDisk ?? 0;
                drive = "X:";
                volume = @"\\?\Volume{test}\";
                return _freeDisk is not null;
            }
        };
        _buffer.BufferInfo += (_, m) => _infos.Add(m);
    }

    public void Dispose()
    {
        _buffer.Dispose();
        _root.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(_rootPath, throwOnMissingSubKey: false);
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private StorageDecision ColdStart()
        => (StorageDecision)typeof(ReplayBufferService).GetMethod("DecideStorage", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(_buffer, new object[] { true })!;

    /// <summary>Free RAM of a 48 GB machine (floor 3 GB), free disk above the 5 GB reserve, both for a five-minute lookback.</summary>
    [Theory]
    // the marker of the last RAM cut is set: normally the disk
    [InlineData(300, true, 40.0, 50.0, BufferStorageKind.Disk, 300)]
    [InlineData(300, true, 40.0, 0.31, BufferStorageKind.Memory, 300)]   // the disk held 15 s
    [InlineData(300, true, 40.0, 0.0, BufferStorageKind.Memory, 300)]    // the disk refused to start
    [InlineData(300, true, 3.5, 0.31, BufferStorageKind.Memory, 90)]     // short of both: the longer one
    [InlineData(300, true, 3.5, 0.9, BufferStorageKind.Disk, 180)]
    // no room for a game beside the ring
    [InlineData(300, false, 3.5, 50.0, BufferStorageKind.Disk, 300)]
    [InlineData(300, false, 3.5, 0.31, BufferStorageKind.Memory, 90)]
    [InlineData(300, false, 3.0, 0.0, BufferStorageKind.Disk, 0)]        // nothing fits anywhere: the disk says why
    // too long for the RAM limit
    [InlineData(1800, false, 40.0, 50.0, BufferStorageKind.Disk, 1800)]
    [InlineData(1800, false, 40.0, 0.31, BufferStorageKind.Memory, 300)]
    [InlineData(1800, false, 40.0, 2.5, BufferStorageKind.Disk, 600)]
    public void Automatic_takes_the_storage_that_holds_more(int length, bool recentlyCut, double freeRamGB, double diskAboveReserveGB,
        BufferStorageKind expected, int seconds)
    {
        _settings.Current.ReplayBuffer.DurationSeconds = length;
        if (recentlyCut) _record.WriteLowMemory(DateTime.UtcNow.AddHours(-1));
        _ram = new RamStatus(48 * GB, (long)(freeRamGB * GB));
        _freeDisk = (long)((5 + diskAboveReserveGB) * GB);

        var d = ColdStart();

        Assert.Equal(expected, d.Kind);
        int holds = d.Kind == BufferStorageKind.Memory ? d.LookbackSeconds : _buffer.Forecast(length).Decision.EffectiveSeconds;
        Assert.Equal(seconds, holds);
        // The settings page announces what the start does.
        var page = _buffer.PlanStorage(length);
        Assert.Equal((d.Kind, d.LookbackSeconds, d.Shortened), (page.Kind, page.LookbackSeconds, page.Shortened));
        // The advice to choose "Automatic" or the disk belongs to the other reasons of a short RAM ring (BufferStatusText).
        if (page.Kind == BufferStorageKind.Memory && page.Shortened) Assert.Equal(StorageReason.DiskTooSmall, page.Reason);
    }

    [Fact]
    public void A_drive_that_cannot_be_measured_is_no_reason_to_stay_off_while_the_ram_is_free()
    {
        _record.WriteLowMemory(DateTime.UtcNow.AddHours(-1));
        _freeDisk = null;   // a network folder
        Assert.Equal(BufferStorageKind.Memory, ColdStart().Kind);
    }

    [Fact]
    public void Only_automatic_chooses_and_av1_has_no_choice()
    {
        _freeDisk = 5 * GB + 310 * MB;
        _settings.Current.ReplayBuffer.StorageMode = BufferStorageMode.Disk;
        Assert.Equal(BufferStorageKind.Disk, ColdStart().Kind);

        _settings.Current.ReplayBuffer.StorageMode = BufferStorageMode.Auto;
        _settings.Current.Video.Codec = "av1_amf";
        var av1 = ColdStart();
        Assert.Equal((BufferStorageKind.Disk, StorageReason.CodecUnsupported), (av1.Kind, av1.Reason));
    }

    [Fact]
    public void A_ram_ring_taken_for_a_full_drive_says_so_and_names_what_limits_it()
    {
        _settings.Current.ReplayBuffer.DurationSeconds = 1800;
        _freeDisk = 5 * GB + 310 * MB;

        var d = ColdStart();

        Assert.Equal(StorageReason.DiskTooSmall, d.Reason);
        Assert.Contains("X:", Assert.Single(_infos));
        Assert.Equal((LookbackLimit.RamLimit, 300), (_buffer.Status.Reason, _buffer.Status.PossibleSeconds));
    }

    // ---- the way back from a RAM ring that was only taken because the disk was too small ----

    private T Call<T>(string method, params object[] args)
        => (T)typeof(ReplayBufferService).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(_buffer, args)!;

    private void Set(string field, object? value)
        => typeof(ReplayBufferService).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(_buffer, value);

    /// <summary>What StartCore does up to the storage decision: the folder first, then RAM or disk.</summary>
    private StorageDecision Start(bool cold)
    {
        Set("_folderProblem", Call<string?>("PrepareBufferFolder"));
        return Call<StorageDecision>("DecideStorage", cold);
    }

    /// <summary>30 minutes wanted, a disk limit of 1 GB: the RAM ring holds 5 of them.</summary>
    private void ShortRamRing()
    {
        _settings.Current.ReplayBuffer.DurationSeconds = 1800;
        _settings.Current.ReplayBuffer.MaxDiskMB = 1024;
        var d = Start(cold: true);
        Assert.Equal((BufferStorageKind.Memory, StorageReason.DiskTooSmall, 300), (d.Kind, d.Reason, d.LookbackSeconds));
        Assert.True(_buffer.MemoryLimited);
    }

    /// <summary>The next warm restart records where the settings page says it does.</summary>
    private void AssertRestartsOn(BufferStorageKind kind)
    {
        Assert.Equal(kind, Start(cold: false).Kind);
        Assert.Equal(kind, _buffer.PlanStorage(_settings.Current.ReplayBuffer.DurationSeconds).Kind);
    }

    [Fact]
    public void Raising_the_disk_limit_brings_the_full_length_without_switching_the_buffer_off()
    {
        ShortRamRing();
        _settings.Current.ReplayBuffer.MaxDiskMB = 16384;
        AssertRestartsOn(BufferStorageKind.Disk);
        Assert.False(_buffer.MemoryLimited);
    }

    [Fact]
    public void Lowering_the_disk_reserve_does_too()
    {
        _settings.Current.ReplayBuffer.MinimumFreeDiskMB = 65536;
        _settings.Current.ReplayBuffer.DurationSeconds = 1800;
        _settings.Current.ReplayBuffer.MaxDiskMB = 16384;
        _freeDisk = 64 * GB;
        Assert.Equal(StorageReason.DiskTooSmall, Start(cold: true).Reason);
        _settings.Current.ReplayBuffer.MinimumFreeDiskMB = 5120;
        AssertRestartsOn(BufferStorageKind.Disk);
    }

    [Fact]
    public void Another_buffer_folder_does_too()
    {
        _settings.Current.ReplayBuffer.DurationSeconds = 1800;
        _freeDisk = 5 * GB + 310 * MB;
        Assert.Equal(StorageReason.DiskTooSmall, Start(cold: true).Reason);
        _settings.Current.Output.BufferFolder = Path.Combine(_dir, "roomy");
        _freeDisk = 500 * GB;
        AssertRestartsOn(BufferStorageKind.Disk);
    }

    [Fact]
    public void A_limit_that_does_not_help_keeps_the_ram_ring_and_its_footage()
    {
        ShortRamRing();
        var ring = typeof(ReplayBufferService).GetField("_memory", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var before = ring.GetValue(_buffer);
        _settings.Current.ReplayBuffer.MaxDiskMB = 512;
        AssertRestartsOn(BufferStorageKind.Memory);
        Assert.Same(before, ring.GetValue(_buffer));
        Assert.Single(_infos);   // no second toast
    }

    [Fact]
    public void Space_that_became_free_does_not_throw_the_ram_ring_away_at_the_next_alt_tab()
    {
        _settings.Current.ReplayBuffer.DurationSeconds = 1800;
        _freeDisk = 5 * GB + 310 * MB;
        Assert.Equal(StorageReason.DiskTooSmall, Start(cold: true).Reason);
        _freeDisk = 500 * GB;
        Assert.Equal(BufferStorageKind.Memory, Start(cold: false).Kind);
        Assert.Equal(BufferStorageKind.Disk, Start(cold: true).Kind);   // switched off and on again
    }

    [Fact]
    public void A_healthy_disk_ring_stays_on_the_disk_whatever_the_limits_become()
    {
        _settings.Current.ReplayBuffer.DurationSeconds = 1800;
        _settings.Current.ReplayBuffer.MaxDiskMB = 16384;
        Assert.Equal(BufferStorageKind.Disk, Start(cold: true).Kind);
        _settings.Current.ReplayBuffer.MaxDiskMB = 1024;
        _settings.Current.ReplayBuffer.MinimumFreeDiskMB = 10240;
        Assert.Equal(BufferStorageKind.Disk, Start(cold: false).Kind);
    }

    [Fact]
    public void A_ram_ring_that_holds_the_whole_length_is_left_alone_and_the_change_is_not_made_up_for_later()
    {
        // The disk was wanted only because of a RAM cut some days ago; the RAM holds all five minutes.
        _record.WriteLowMemory(DateTime.UtcNow.AddHours(-1));
        _settings.Current.ReplayBuffer.MaxDiskMB = 512;
        var d = Start(cold: true);
        Assert.Equal((BufferStorageKind.Memory, StorageReason.DiskTooSmall, false), (d.Kind, d.Reason, d.Shortened));

        _ram = new RamStatus(48 * GB, 4 * GB);   // no room for a game beside it: a new decision would take the disk
        _settings.Current.ReplayBuffer.MaxDiskMB = 16384;
        Assert.Equal(BufferStorageKind.Memory, Start(cold: false).Kind);

        // The low-RAM guard cuts it afterwards: an Alt-Tab is no reason to switch, nothing was changed since.
        Set("_memoryLimited", true);
        Assert.Equal(BufferStorageKind.Memory, Start(cold: false).Kind);
    }
}
