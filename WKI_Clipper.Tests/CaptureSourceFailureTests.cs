using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Win32;
using WKI_Clipper.Models;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

/// <summary>
/// What a lost capture source does to the running buffer: a window that changed its size is everyday life and restarts it
/// silently, a sound source that keeps failing must not take the picture with it.
/// </summary>
public sealed class CaptureSourceFailureTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wki_srcfail_" + Guid.NewGuid().ToString("N"));
    private readonly string _rootPath = @"Software\WKI_Clipper_Tests_SrcFail_" + Guid.NewGuid().ToString("N");
    private readonly RegistryKey _root;
    private readonly ReplayBufferService _buffer;
    private readonly ConcurrentQueue<string> _errors = new();
    private readonly ConcurrentQueue<string> _infos = new();
    private readonly string? _ffmpeg = FFmpegTestSupport.Find();
    private volatile int _starts;
    private DateTime _now = new(2026, 12, 22, 20, 0, 0, DateTimeKind.Utc);

    public CaptureSourceFailureTests()
    {
        Directory.CreateDirectory(_dir);
        _root = Registry.CurrentUser.CreateSubKey(_rootPath);
        var settings = new SettingsService(_dir);
        var o = settings.Current.Output;
        o.BufferFolder = Path.Combine(_dir, "buffer");
        o.ClipsFolder = Path.Combine(_dir, "clips");
        o.ScreenshotsFolder = Path.Combine(_dir, "shots");
        settings.Current.Capture.Mode = CaptureMode.Monitor;
        var topology = TestDisplays.Topology(TestDisplays.Lg());
        _buffer = new ReplayBufferService(settings, new BufferFolderRecord(_root))
        {
            Topology = new DisplayTopologyCache(() => topology, () => topology.Fingerprint),
            InputDesktopAvailable = () => true,
            Clock = () => _now,
            StartRunOverride = _ =>
            {
                // "It records": a process that lives (nothing but that is asked of it).
                var standIn = new FFmpegService(_ffmpeg);
                standIn.Start("-hide_banner -loglevel error -re -f lavfi -i anullsrc -t 120 -f null -");
                Field("_ffmpeg").SetValue(_buffer, standIn);
                _starts++;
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
            catch { System.Threading.Thread.Sleep(50); }
        }
    }

    private static FieldInfo Field(string name) => typeof(ReplayBufferService).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!;
    private object? Call(string method, params object[] args)
        => typeof(ReplayBufferService).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(_buffer, args);
    private int Generation => (int)Field("_generation").GetValue(_buffer)!;

    private async Task StartAsync()
    {
        _buffer.Start();
        await WaitUntil(() => _buffer.IsRunning);
    }

    /// <summary>Something happens to the running source; waits for the restart it causes.</summary>
    private async Task RestartAfter(Action what)
    {
        int before = _starts;
        what();
        await WaitUntil(() => _starts > before && _buffer.IsRunning);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++) await Task.Delay(50);
        Assert.True(condition(), "timed out");
    }

    [Fact]
    public async Task Six_window_size_changes_in_a_minute_keep_the_buffer_running_without_a_word()
    {
        if (_ffmpeg is null) return;
        await StartAsync();
        for (int i = 0; i < 6; i++)
        {
            _now = _now.AddSeconds(8);
            await RestartAfter(() => Call("WindowTargetLost", Generation, "size changed", false));
        }

        Assert.True(_buffer.IsRunning);
        Assert.Equal(7, _starts);
        Assert.Empty(_errors);
        Assert.Empty(_infos);
    }

    [Fact]
    public async Task A_capture_error_is_still_counted_and_ends_the_buffer_when_it_keeps_coming()
    {
        if (_ffmpeg is null) return;
        await StartAsync();
        for (int i = 0; i < 3; i++) await RestartAfter(() => Call("WindowTargetLost", Generation, "device removed", true));
        Assert.Equal(3, _infos.Count);

        Call("WindowTargetLost", Generation, "device removed", true);
        await WaitUntil(() => !_errors.IsEmpty);
        Assert.False(_buffer.IsRunning);
    }

    [Fact]
    public async Task A_sound_source_that_keeps_failing_leaves_the_picture_running_and_says_so_once()
    {
        if (_ffmpeg is null) return;
        await StartAsync();
        Field("_audioTracks").SetValue(_buffer, 2);
        for (int i = 0; i < 3; i++) await RestartAfter(() => Call("SourceFailed", Generation, "Microphone: gone", true));
        Assert.Empty(_errors);
        Assert.Null(Call("TakeSilentAudio"));   // so far every restart tried the sound

        await RestartAfter(() => Call("SourceFailed", Generation, "Microphone: gone", true));

        Assert.True(_buffer.IsRunning);
        var message = Assert.Single(_errors);
        Assert.Contains("Microphone: gone", message);
        // This run records silence on the same tracks, so its footage still joins what was recorded before ...
        Assert.Equal(new[] { FFmpegCommandBuilder.SilentAudioInput, FFmpegCommandBuilder.SilentAudioInput },
            (IReadOnlyList<string>)Call("TakeSilentAudio")!);
        Assert.Equal("Microphone: gone", _buffer.AudioWarning);
        // ... and the next one tries the sound again.
        Assert.Null(Call("TakeSilentAudio"));

        // Still broken within the same minute: silent again, but the user knows already.
        await RestartAfter(() => Call("SourceFailed", Generation, "Microphone: gone", true));
        Assert.Single(_errors);
        Assert.True(_buffer.IsRunning);
    }

    [Fact]
    public async Task Sound_failures_do_not_use_up_the_restarts_of_the_picture()
    {
        if (_ffmpeg is null) return;
        await StartAsync();
        for (int i = 0; i < 4; i++) await RestartAfter(() => Call("SourceFailed", Generation, "System audio: gone", true));
        await RestartAfter(() => Call("WindowTargetLost", Generation, "device removed", true));
        Assert.True(_buffer.IsRunning);
    }

    [Fact]
    public async Task A_late_report_of_an_earlier_run_is_ignored()
    {
        if (_ffmpeg is null) return;
        await StartAsync();
        int earlier = Generation;
        await RestartAfter(() => Call("WindowTargetLost", Generation, "size changed", false));

        Call("SourceFailed", earlier, "stale source", false);
        await RestartAfter(() => Call("SourceFailed", Generation, "live source", false));

        Assert.Contains("live source", Assert.Single(_infos));
        Assert.Equal(3, _starts);
    }

    [Fact]
    public async Task Two_sources_of_one_run_failing_together_cost_one_restart()
    {
        if (_ffmpeg is null) return;
        await StartAsync();
        int run = Generation;

        await RestartAfter(() =>
        {
            Call("SourceFailed", run, "first", false);
            Call("SourceFailed", run, "second", false);
        });

        Assert.Single(_infos);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Silent_tracks_record_like_the_real_ones(bool mpegTs)
    {
        if (_ffmpeg is null) return;
        var s = new AppSettings();
        s.Video.Codec = "libx264";
        s.Video.Framerate = 30;
        s.Video.Resolution = ResolutionPreset.Native;
        var tracks = new[] { FFmpegCommandBuilder.SilentAudioInput, FFmpegCommandBuilder.SilentAudioInput };
        string pattern = Path.Combine(_dir, "seg_0_%02d.mp4"), stream = Path.Combine(_dir, "out.ts");
        string args = FFmpegCommandBuilder.Build(s, pattern, segmentOutput: true, segmentDurationSec: 1, segmentWrap: 0,
            audioPipeArgs: tracks, videoInputArgs: "-re -f lavfi -i testsrc2=size=320x180:rate=30",
            keyframes: KeyframeMode.ForcedAtSegmentBoundary, mpegTsPipe: mpegTs);
        if (mpegTs) args = args.Replace("pipe:1", $"\"{stream}\"");
        // The picture ends the run after four seconds, as "q" does in the app.
        args = args.Replace("testsrc2=size=320x180:rate=30", "testsrc2=size=320x180:rate=30:duration=4").Replace("-c:a aac", "-shortest -c:a aac");

        var began = DateTime.UtcNow;
        Assert.Equal(0, await RunAsync(args));
        Assert.InRange((DateTime.UtcNow - began).TotalSeconds, 3, 15);

        string file = mpegTs ? stream : Directory.GetFiles(_dir, "seg_0_*.mp4").Order().First();
        if (!mpegTs) Assert.True(Directory.GetFiles(_dir, "seg_0_*.mp4").Length >= 3);
        var probe = new ConcurrentQueue<string>();
        await RunAsync($"-hide_banner -i \"{file}\"", probe);
        Assert.Equal(2, probe.Count(l => l.Contains("Audio: aac") && l.Contains("48000 Hz, stereo")));
    }

    private async Task<int> RunAsync(string args, ConcurrentQueue<string>? stderr = null)
    {
        using var run = new FFmpegService(_ffmpeg);
        var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        run.StdErrLine += (_, line) => stderr?.Enqueue(line ?? "");
        run.Exited += (_, code) => done.TrySetResult(code);
        run.Start(args);
        int exit = await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
        run.WaitForStdErrEnd(TimeSpan.FromSeconds(2));
        return exit;
    }
}
