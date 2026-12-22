using System;
using System.IO;
using System.Reflection;
using Microsoft.Win32;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

/// <summary>What the pages say about the lookback: configured, possible, filled - and why it is shorter.</summary>
public sealed class BufferStatusTests
{
    private const long GiB = 1L << 30;
    private static readonly LimitCause LowRam = new(LookbackLimit.LowRam, 2 * GiB);
    private static readonly LimitCause DriveFull = new(LookbackLimit.DriveFull, 6 * GiB, "C:");

    [Fact]
    public void The_configured_length_without_a_cap_has_no_reason()
    {
        var s = BufferStatus.From(running: true, 300, filledSeconds: 40, 0, null, 0, null);
        Assert.Equal(new BufferStatus(true, 300, 300, 40, LookbackLimit.None, 0, ""), s);
        Assert.False(s.Shortened);
    }

    [Fact]
    public void A_ram_cap_names_the_free_ram()
    {
        var s = BufferStatus.From(true, 300, 15, 15, LowRam, 0, null);
        Assert.Equal(new BufferStatus(true, 300, 15, 15, LookbackLimit.LowRam, 2 * GiB, ""), s);
        Assert.True(s.Shortened);
    }

    [Fact]
    public void A_disk_cap_names_the_drive()
    {
        var s = BufferStatus.From(true, 300, 10, 0, null, 60, DriveFull);
        Assert.Equal(60, s.PossibleSeconds);
        Assert.Equal(LookbackLimit.DriveFull, s.Reason);
        Assert.Equal("C:", s.Drive);
        Assert.Equal(6 * GiB, s.LimitBytes);
    }

    [Fact]
    public void Of_two_caps_the_shorter_one_is_the_reason()
    {
        Assert.Equal(LookbackLimit.LowRam, BufferStatus.From(true, 300, 0, 30, LowRam, 60, DriveFull).Reason);
        Assert.Equal(LookbackLimit.DriveFull, BufferStatus.From(true, 300, 0, 60, LowRam, 30, DriveFull).Reason);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(120)]
    public void A_cap_that_still_covers_the_configured_length_is_no_shortening(int cap)
    {
        // The guard may trim the RAM budget and still hold everything, or the user picked a shorter length meanwhile.
        var s = BufferStatus.From(true, 60, 60, cap, LowRam, 0, null);
        Assert.Equal(60, s.PossibleSeconds);
        Assert.Equal(LookbackLimit.None, s.Reason);
        Assert.Equal(0, s.LimitBytes);
    }

    [Theory]
    [InlineData(-3, 0)]
    [InlineData(12, 12)]
    [InlineData(500, 15)]
    public void The_filled_length_stays_between_nothing_and_what_is_possible(int measured, int expected)
        => Assert.Equal(expected, BufferStatus.From(true, 300, measured, 15, LowRam, 0, null).FilledSeconds);

    [Fact]
    public void A_buffer_that_had_to_stop_says_why_nothing_is_possible()
    {
        var s = BufferStatus.From(running: false, 300, 0, 0, null, 0, null, stoppedBy: DriveFull);
        Assert.Equal(new BufferStatus(false, 300, 0, 0, LookbackLimit.DriveFull, 6 * GiB, "C:"), s);

        // Switched off by the user: nothing is wrong, the next start gives the configured length.
        var off = BufferStatus.From(false, 300, 0, 0, null, 0, null);
        Assert.Equal(300, off.PossibleSeconds);
        Assert.Equal(LookbackLimit.None, off.Reason);
        Assert.False(off.Shortened);
    }

    [Theory]
    [InlineData(200, 0, LookbackLimit.DiskLimit, 8)]   // plenty of space: the limit the user set
    [InlineData(6, 0, LookbackLimit.DriveFull, 6)]     // the drive itself is short: what is free on it
    [InlineData(6, 6, LookbackLimit.DriveFull, 6)]     // the own segments count as free: 6 + 6 - 5 = 7 GiB
    [InlineData(6, 7, LookbackLimit.DiskLimit, 8)]     // 8 GiB either way: the setting is the one to change
    public void The_smaller_of_disk_limit_and_free_space_is_the_reason(long freeGiB, long ownGiB, LookbackLimit expected, long expectedGiB)
        => Assert.Equal(new LimitCause(expected, expectedGiB * GiB, "D:"),
            DiskPlan.LimitOf(freeGiB * GiB, ownGiB * GiB, maxDiskMB: 8192, minimumFreeDiskMB: 5120, "D:"));
}

/// <summary>The status of the service itself, without an ffmpeg.</summary>
public sealed class BufferStatusServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wki_status_" + Guid.NewGuid().ToString("N"));
    private readonly string _rootPath = @"Software\WKI_Clipper_Tests_Status_" + Guid.NewGuid().ToString("N");
    private readonly RegistryKey _root;
    private readonly SettingsService _settings;
    private readonly ReplayBufferService _buffer;

    public BufferStatusServiceTests()
    {
        Directory.CreateDirectory(_dir);
        _root = Registry.CurrentUser.CreateSubKey(_rootPath);
        _settings = new SettingsService(_dir);
        _settings.Current.Output.BufferFolder = Path.Combine(_dir, "buffer");
        _settings.Current.ReplayBuffer.DurationSeconds = 300;
        _buffer = new ReplayBufferService(_settings, new BufferFolderRecord(_root));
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

    [Fact]
    public void The_service_reports_its_caps_and_their_causes()
    {
        Assert.Equal(new BufferStatus(false, 300, 300, 0, LookbackLimit.None, 0, ""), _buffer.Status);

        Set("_memoryCapSeconds", 45);
        Set("_memoryCause", new LimitCause(LookbackLimit.LowRam, 3L << 30));
        Assert.Equal(new BufferStatus(false, 300, 45, 0, LookbackLimit.LowRam, 3L << 30, ""), _buffer.Status);
        Assert.Equal(_buffer.EffectiveDurationSeconds, _buffer.Status.PossibleSeconds);
    }

    [Fact]
    public void A_ram_ring_shortened_by_the_users_own_limit_says_so()
    {
        _settings.Current.ReplayBuffer.StorageMode = BufferStorageMode.Memory;
        _settings.Current.ReplayBuffer.DurationSeconds = 1800;
        _settings.Current.ReplayBuffer.MaxMemoryMB = 256;
        var d = (StorageDecision)typeof(ReplayBufferService).GetMethod("DecideStorage", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(_buffer, new object[] { true })!;
        if (d.Kind != BufferStorageKind.Memory || d.Reason != StorageReason.MemoryChosen) return;   // a machine short of RAM right now

        var s = _buffer.Status;
        Assert.Equal(LookbackLimit.RamLimit, s.Reason);
        Assert.Equal(256L << 20, s.LimitBytes);
        Assert.Equal(d.LookbackSeconds, s.PossibleSeconds);
        Assert.Equal(1800, s.ConfiguredSeconds);
    }
}
