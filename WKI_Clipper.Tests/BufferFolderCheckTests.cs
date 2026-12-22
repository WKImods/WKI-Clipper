using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using Microsoft.Win32;
using WKI_Clipper.Models;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

/// <summary>
/// What the buffer demands of its folder: the folder itself must be a real one, a moved AppData above it is fine. And a
/// RAM buffer starts whatever the folder it does not use looks like.
/// </summary>
public sealed class BufferFolderCheckTests : IDisposable
{
    private const long GB = 1L << 30;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wki_foldercheck_" + Guid.NewGuid().ToString("N"));
    private readonly string _target;
    private readonly string _link;
    private readonly string _rootPath = @"Software\WKI_Clipper_Tests_FolderCheck_" + Guid.NewGuid().ToString("N");
    private readonly RegistryKey _root;
    private readonly BufferFolderRecord _record;
    private readonly SettingsService _settings;
    private readonly ReplayBufferService _buffer;
    private readonly List<string> _errors = new();
    private RamStatus _ram = new(48 * GB, 40 * GB);
    private int _starts;

    public BufferFolderCheckTests()
    {
        _target = Path.Combine(_dir, "moved");
        _link = Path.Combine(_dir, "link");
        Directory.CreateDirectory(_target);
        using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{_link}\" \"{_target}\"")
               { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!) p.WaitForExit();
        Assert.True((File.GetAttributes(_link) & FileAttributes.ReparsePoint) != 0);

        _root = Registry.CurrentUser.CreateSubKey(_rootPath);
        _record = new BufferFolderRecord(_root);
        _settings = new SettingsService(_dir);
        var s = _settings.Current;
        s.Output.ClipsFolder = Path.Combine(_dir, "clips");
        s.Output.ScreenshotsFolder = Path.Combine(_dir, "shots");
        s.Capture.Mode = CaptureMode.Monitor;
        s.Video.Codec = "h264_amf";
        s.ReplayBuffer.DurationSeconds = 60;
        var topology = TestDisplays.Topology(TestDisplays.Lg());
        _buffer = new ReplayBufferService(_settings, _record)
        {
            Topology = new DisplayTopologyCache(() => topology, () => topology.Fingerprint),
            ReadRam = () => _ram,
            StartRunOverride = _ => _starts++
        };
        _buffer.BufferError += (_, m) => _errors.Add(m);
    }

    public void Dispose()
    {
        _buffer.Dispose();
        _root.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(_rootPath, throwOnMissingSubKey: false);
        try { Directory.Delete(_link); } catch { }   // the junction only, not what it points to
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private void Start(string folder, BufferStorageMode mode)
    {
        _settings.Current.Output.BufferFolder = folder;
        _settings.Current.ReplayBuffer.StorageMode = mode;
        typeof(ReplayBufferService).GetMethod("StartCore", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(_buffer, new object[] { true });
    }

    /// <summary>A folder that is ours by the record and a link to somewhere else, with a segment behind it.</summary>
    private string LinkedFolderWithASegment()
    {
        _record.AddCreated(_link);
        string segment = Path.Combine(_target, "seg_0_00.mp4");
        File.WriteAllText(segment, "x");
        return segment;
    }

    [Theory]
    [InlineData(BufferStorageMode.Disk)]
    [InlineData(BufferStorageMode.Auto)]
    [InlineData(BufferStorageMode.Memory)]
    public void A_buffer_folder_below_a_moved_folder_works(BufferStorageMode mode)
    {
        Start(Path.Combine(_link, "buffer"), mode);
        Assert.Equal(1, _starts);
        Assert.Empty(_errors);
        Assert.True(Directory.Exists(Path.Combine(_target, "buffer")));
        Assert.True(DiskProbe.TryCacheBytes(Path.Combine(_link, "buffer"), out _));
    }

    [Fact]
    public void A_buffer_folder_that_is_a_link_itself_is_no_place_for_a_disk_ring()
    {
        string segment = LinkedFolderWithASegment();
        Start(_link, BufferStorageMode.Disk);
        Assert.Equal(0, _starts);
        Assert.Single(_errors);
        Assert.False(DiskProbe.TryCacheBytes(_link, out _));
        Assert.True(File.Exists(segment));
    }

    [Theory]
    [InlineData(BufferStorageMode.Memory)]
    [InlineData(BufferStorageMode.Auto)]
    public void A_ram_buffer_starts_with_an_unusable_folder_and_leaves_it_alone(BufferStorageMode mode)
    {
        string segment = LinkedFolderWithASegment();
        Start(_link, mode);
        Assert.Equal(1, _starts);
        Assert.Empty(_errors);
        Assert.True(File.Exists(segment));
        Assert.True((File.GetAttributes(_link) & FileAttributes.Hidden) == 0);
        Assert.Null(_record.Read());   // not the buffer's folder: the next usable one is not "moved away from" it

        // Automatic would go to the disk after a RAM cut - not to this one.
        _record.WriteLowMemory(DateTime.UtcNow);
        Assert.Equal(BufferStorageKind.Memory, _buffer.PlanStorage(60).Kind);
    }

    [Fact]
    public void An_occupied_subfolder_or_one_that_cannot_be_created_does_not_stop_a_ram_buffer_either()
    {
        string users = Path.Combine(_dir, "users");
        Directory.CreateDirectory(Path.Combine(users, "WKI_ReplayCache"));
        File.WriteAllText(Path.Combine(users, "holiday.mp4"), "mine");
        File.WriteAllText(Path.Combine(users, "WKI_ReplayCache", "notes.txt"), "mine");
        Start(users, BufferStorageMode.Disk);
        Assert.Equal((0, 1), (_starts, _errors.Count));
        Start(users, BufferStorageMode.Memory);
        Assert.Equal((1, 1), (_starts, _errors.Count));

        string blocked = Path.Combine(_dir, "file");
        File.WriteAllText(blocked, "x");
        Start(Path.Combine(blocked, "buffer"), BufferStorageMode.Disk);
        Assert.Equal((1, 2), (_starts, _errors.Count));
        Start(Path.Combine(blocked, "buffer"), BufferStorageMode.Memory);
        Assert.Equal((2, 2), (_starts, _errors.Count));
        Assert.True(File.Exists(Path.Combine(users, "WKI_ReplayCache", "notes.txt")));
    }

    [Fact]
    public void Automatic_with_neither_ram_nor_a_usable_folder_names_the_folder()
    {
        LinkedFolderWithASegment();
        _buffer.StartRunOverride = null;   // up to the storage decision; it refuses before anything is started
        _buffer.ProbeFreeSpace = (string folder, out long free, out string drive, out string volume) =>
        {
            (free, drive, volume) = (0, "X:", "v");
            return true;
        };
        _ram = new RamStatus(48 * GB, 3 * GB);
        Start(_link, BufferStorageMode.Auto);
        Assert.False(_buffer.IsRunning);
        Assert.DoesNotContain("X:", Assert.Single(_errors));
    }

    [Fact]
    public void A_length_only_the_disk_could_hold_is_shortened_and_the_folder_is_named()
    {
        LinkedFolderWithASegment();
        var infos = new List<string>();
        _buffer.BufferInfo += (_, m) => infos.Add(m);
        _settings.Current.ReplayBuffer.DurationSeconds = 1800;
        Start(_link, BufferStorageMode.Auto);
        var d = (StorageDecision)typeof(ReplayBufferService).GetMethod("DecideStorage", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(_buffer, new object[] { true })!;
        Assert.Equal((BufferStorageKind.Memory, true), (d.Kind, d.Shortened));
        Assert.Single(infos);
        Assert.True(infos[0].Contains("Pufferpfad") || infos[0].Contains("cache path"), infos[0]);
    }

    [Fact]
    public void Av1_needs_the_folder_in_every_mode()
    {
        LinkedFolderWithASegment();
        _settings.Current.Video.Codec = "av1_amf";
        Start(_link, BufferStorageMode.Auto);
        Assert.Equal((0, 1), (_starts, _errors.Count));
    }
}
