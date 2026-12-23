using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using NAudio.Wave;
using WKI_Clipper.Models;
using WKI_Clipper.Services;
using Xunit;
using Xunit.Abstractions;

namespace WKI_Clipper.Tests;

/// <summary>Where the RAM ring cuts, with hand-made MPEG-TS packets: only the times of the pictures matter here.</summary>
public sealed class MpegTsCutTests
{
    private const int PmtPid = 0x100, VideoPid = 0x101;

    private static byte[] Packet(int pid, byte[] payload, bool key = false)
    {
        var p = Enumerable.Repeat((byte)0xFF, MpegTs.PacketSize).ToArray();
        p[0] = MpegTs.SyncByte;
        p[1] = (byte)(0x40 | pid >> 8);
        p[2] = (byte)pid;
        p[3] = 0x30;                       // adaptation field + payload
        p[4] = 1;
        p[5] = (byte)(key ? 0x40 : 0);     // random access = key frame
        payload.CopyTo(p, 6);
        return p;
    }

    private static byte[] Picture(double seconds, bool key)
    {
        long t = (long)Math.Round(seconds * MpegTs.ClockRate);
        return Packet(VideoPid, new byte[]
        {
            0, 0, 1, 0xE0, 0, 0, 0x80, 0x80, 5,
            (byte)(0x21 | (t >> 30 & 7) << 1), (byte)(t >> 22), (byte)(1 | (t >> 15 & 0x7F) << 1), (byte)(t >> 7), (byte)(1 | (t & 0x7F) << 1),
        }, key);
    }

    /// <summary>The segments (start, end) in seconds. Key frames come where ffmpeg's expression puts them: gte(t, n_forced*5).</summary>
    private static List<(double Start, double End)> Cut(IEnumerable<double> pictures)
    {
        var sink = new ListSink();
        var segmenter = new MpegTsSegmenter(sink, 5, KeyframePolicy.SegmentTimeDelta(60, KeyframePolicy.Default));
        segmenter.Feed(Packet(MpegTs.PatPid, new byte[] { 0, 0x00, 0xB0, 13, 0, 1, 0xC1, 0, 0, 0, 1, 0xE0 | PmtPid >> 8, PmtPid & 0xFF, 0, 0, 0, 0 }));
        segmenter.Feed(Packet(PmtPid, new byte[]
            { 0, 0x02, 0xB0, 18, 0, 1, 0xC1, 0, 0, 0xE0, 0, 0xF0, 0, 0x1B, 0xE0 | VideoPid >> 8, VideoPid & 0xFF, 0xF0, 0, 0, 0, 0, 0 }));
        int forced = 0;
        foreach (var t in pictures)
        {
            bool key = t >= forced * 5;
            if (key) forced++;
            segmenter.Feed(Picture(t, key));
        }
        return sink.Done.Select(d => (Math.Round(d.Start / 90_000.0, 3), Math.Round(d.End / 90_000.0, 3))).ToList();
    }

    [Fact]
    public void A_late_key_frame_does_not_swallow_the_next_cut()
    {
        // 12 pictures per second; the picture on the 5 s and on the 15 s boundary is missing, so their key frames come late.
        var pictures = Enumerable.Range(0, 12 * 26).Where(n => n is not (60 or 180)).Select(n => n / 12.0);
        Assert.Equal(new (double, double)[] { (0, 5.083), (5.083, 10), (10, 15.083), (15.083, 20), (20, 25) }, Cut(pictures));
    }

    [Fact]
    public void After_a_long_hole_the_cuts_are_back_on_the_boundaries()
    {
        // No picture from 4 s to 17.3 s. ffmpeg then makes up for the boundaries at 5, 10 and 15 s with three key frames in
        // a row; only the first of them cuts, the ring gets no segments of a single picture.
        var pictures = Enumerable.Range(0, 60 * 26).Select(n => n / 60.0).Where(t => t is < 4 or >= 17.3);
        Assert.Equal(new (double, double)[] { (0, 17.3), (17.3, 20), (20, 25) }, Cut(pictures));
    }
}

/// <summary>
/// Next to a game that takes the CPU, the capture may deliver 12 pictures per second instead of the 60 that are set. The
/// encoder counts its own key frame interval in pictures (~250), so the segments grew to 15-20 s: clips ended up to 17 s
/// before the key press, and a 15-second save found nothing at all. Key frames are placed by time now. Recorded in real
/// time with the buffer's own command line, small synthetic pictures and libx264. Returns early without an ffmpeg.
/// </summary>
[Trait("Category", "Integration")]
public sealed class KeyframesByTimeTests : IDisposable
{
    private const int Segment = 5;
    private const int SetFps = 60;

    // 12 of every 61 pictures, unevenly spread: the first picture after a segment boundary comes 0 to 5 frames late, and
    // never by the same amount. That matters for the RAM ring: a late key frame followed by a punctual one is less than a
    // segment apart.
    private static bool Captured(int n) => n * 11 % 61 < 12;
    private const string Select = "select='lt(mod(n*11\\,61)\\,12)'";
    private static readonly double LargestPictureGap = Gaps().Max() / SetFps;
    // The first file on the disk begins with the sound: up to one AAC frame and one picture before the first picture.
    private const double SoundLeadIn = 1024.0 / 48000 + 1.0 / SetFps;

    private static IEnumerable<double> Gaps()
    {
        var n = Enumerable.Range(0, 610).Where(Captured).ToList();
        return n.Zip(n.Skip(1), (a, b) => (double)(b - a));
    }

    private readonly ITestOutputHelper _out;
    private readonly string? _ffmpeg = FFmpegTestSupport.Find();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wki_kft_" + Guid.NewGuid().ToString("N"));
    private readonly string _rootPath = @"Software\WKI_Clipper_Tests_KFT_" + Guid.NewGuid().ToString("N");
    private readonly RegistryKey _root;
    private readonly SettingsService _settings;
    private readonly ReplayBufferService _buffer;
    private readonly List<ReplaySavedInfo> _saved = new();
    private readonly List<SaveFailure> _failed = new();

    private string BufferDir => Path.Combine(_dir, "buffer");

    public KeyframesByTimeTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(BufferDir);
        _root = Registry.CurrentUser.CreateSubKey(_rootPath);
        new BufferFolderRecord(_root).AddCreated(BufferDir);
        _settings = new SettingsService(_dir);
        var s = _settings.Current;
        s.Output.BufferFolder = BufferDir;
        s.Output.ClipsFolder = Path.Combine(_dir, "clips");
        s.Output.ScreenshotsFolder = Path.Combine(_dir, "shots");
        s.Output.SortByGame = false;
        s.Video.Codec = "libx264";
        s.Video.Framerate = SetFps;
        s.Video.Resolution = ResolutionPreset.Native;
        s.ReplayBuffer.DurationSeconds = 15;
        s.ReplayBuffer.SegmentDurationSeconds = Segment;
        _buffer = new ReplayBufferService(_settings, new BufferFolderRecord(_root)) { FfmpegPathOverride = _ffmpeg };
        _buffer.ReplaySaved += (_, i) => _saved.Add(i);
        _buffer.SaveFailed += (_, f) => _failed.Add(f);
    }

    public void Dispose()
    {
        _buffer.Dispose();
        _root.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(_rootPath, throwOnMissingSubKey: false);
        for (int i = 0; i < 20; i++)
        {
            try { Directory.Delete(_dir, recursive: true); return; }
            catch (DirectoryNotFoundException) { return; }
            catch { Thread.Sleep(100); }
        }
    }

    private void Set(string field, object value)
        => (typeof(ReplayBufferService).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingFieldException(nameof(ReplayBufferService), field)).SetValue(_buffer, value);

    /// <summary>
    /// Records with the buffer's own command line, presses F9 after <paramref name="pressAt"/> seconds with the recording
    /// running, and lets <paramref name="end"/> finish it. Returns the clip and the lengths of the complete segments.
    /// </summary>
    private async Task<(string? Clip, List<double> Lengths)> RecordAndSaveAsync(bool ram, string videoArgs, string audioArgs,
        double pressAt, Func<FFmpegService, Task> end, Func<string, string>? change = null)
    {
        var mode = KeyframePolicy.Effective(_settings.Current.ReplayBuffer);
        var ring = RingPlan.Create(15, Segment);
        var args = FFmpegCommandBuilder.Build(_settings.Current, Path.Combine(BufferDir, "seg_0_%02d.mp4"), segmentOutput: true,
            segmentDurationSec: Segment, segmentWrap: ring.Wrap, audioPipeArgs: new[] { audioArgs },
            source: TestSources.Output(0), videoInputArgs: videoArgs, keyframes: mode, mpegTsPipe: ram);

        using var store = new MemorySegmentStore(64L << 20);
        using var ffmpeg = new FFmpegService(_ffmpeg);
        var errors = new ConcurrentQueue<string>();
        // What ffmpeg says about every sound pipe ("Guessed Channel Layout: stereo") is no error.
        ffmpeg.StdErrLine += (_, l) => { if (!string.IsNullOrWhiteSpace(l) && !l.Contains("Guessed Channel")) errors.Enqueue(l); };
        ffmpeg.Start(change?.Invoke(args) ?? args);
        var started = DateTime.UtcNow;
        using var feed = ram
            ? new MemoryBufferFeed(ffmpeg.StandardOutputStream!, store.OpenWriter(0), Segment,
                KeyframePolicy.SegmentTimeDelta(SetFps, mode), () => ffmpeg.StopRequested)
            : null;
        feed?.Start();

        var identity = new SegmentIdentity("wgc:100:160x90", $"libx264|60|Native|a1|wgc|{mode}");
        Set("_bufferDir", BufferDir);
        Set("_generation", 0);
        Set("_currentIdentity", identity);
        Set("_runningRing", ring);
        if (ram) Set("_memory", store);
        Set("_epoch", new BufferEpoch(ring, identity, 0, BufferDir, ram ? store : null));
        Set("_sessionStartUtc", started.AddSeconds(-1));
        Set("_ffmpeg", ffmpeg);
        var generations = (ConcurrentDictionary<int, GenerationInfo>)typeof(ReplayBufferService)
            .GetField("_generations", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_buffer)!;
        generations[0] = new GenerationInfo(0, identity, "Arma", started, null);

        await Task.Delay(started.AddSeconds(pressAt) - DateTime.UtcNow);
        var clip = await _buffer.SaveLastAsync();

        await end(ffmpeg);
        ffmpeg.WaitForStdErrEnd(TimeSpan.FromSeconds(5));
        if (feed is not null) Assert.True(feed.WaitForEnd(TimeSpan.FromSeconds(10)), "the reader did not finish");
        Assert.Empty(errors);

        var lengths = ram
            ? store.Snapshot().Select(s => s.Duration.TotalSeconds).ToList()
            : FfRun.SegmentsOf(BufferDir, 0).SkipLast(1)   // the last one is what the end of the recording left over
                .Select(f => Mp4Duration.TryReadConcatDuration(f, out var d) ? d.TotalSeconds : -1).ToList();
        _out.WriteLine($"{(ram ? "RAM" : "disk")}, {mode}: segments {string.Join(" / ", lengths.Select(l => l.ToString("0.000")))} s");
        return (clip, lengths);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task With_12_of_60_pictures_a_segment_stays_a_segment_and_a_15_second_save_finds_material(bool ram)
    {
        if (_ffmpeg is null) return;
        const int seconds = 27;
        // The press comes in the middle of a segment.
        var (clip, lengths) = await RecordAndSaveAsync(ram, $"-re -f lavfi -t {seconds} -i \"testsrc2=s=160x90:r={SetFps},{Select}\"",
            FFmpegCommandBuilder.SilentAudioInput, pressAt: 22.5,
            end: async ffmpeg => { while (ffmpeg.IsRunning) await Task.Delay(100); },
            change: args => args.Replace("-c:a aac", "-shortest -c:a aac"));   // the silent track has no end of its own

        Assert.True(lengths.Count >= 5, $"only {lengths.Count} complete segments in {seconds} s: {string.Join(" / ", lengths)}");
        Assert.All(lengths, (l, i) => Assert.InRange(l, Segment - LargestPictureGap - 0.001,
            Segment + LargestPictureGap + 0.001 + (i == 0 ? SoundLeadIn : 0)));

        Assert.Empty(_failed);
        Assert.NotNull(clip);
        var info = Assert.Single(_saved);
        Assert.Empty(info.Gaps);
        // Whole segments that ended inside the last 15 s, the newest of them at most one segment before the press.
        Assert.InRange(info.Seconds, 15 - LargestPictureGap - 0.001, 15 + LargestPictureGap + 0.001);
        _out.WriteLine($"saved {info.Seconds:0.000} s");
    }

    // The same through the app's own pipes, for a captured window: the pump gets 12 pictures per second through instead of 60.
    // Those used to count as a fifth of a second, so the segments took 25 s and the picture was far behind the sound.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_slowed_window_pump_keeps_the_segments_and_the_sound_in_time(bool ram)
    {
        if (_ffmpeg is null) return;
        using var window = new FlashAndBeep(atSeconds: 8.2, msPerPicture: 80);
        var (clip, lengths) = await RecordAndSaveAsync(ram, window.VideoArgs, window.AudioArgs, pressAt: 12.5,
            end: ffmpeg => ffmpeg.StopAsync(TimeSpan.FromSeconds(10)));

        Assert.True(lengths.Count >= 2, $"only {lengths.Count} complete segments in 12.5 s");
        Assert.Empty(_failed);
        Assert.NotNull(clip);
        Assert.All(lengths.Take(2), l => Assert.InRange(l, Segment - 0.5, Segment + 0.5));
        window.AssertInTime(_ffmpeg, clip!, _out);
    }

    /// <summary>Ctrl+F9: one mp4, no segments. ffmpeg used to fill it up to 60 pictures per second itself.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(80)]
    public async Task A_window_recording_keeps_the_sound_in_time(int msPerPicture)
    {
        if (_ffmpeg is null) return;
        using var window = new FlashAndBeep(atSeconds: 5, msPerPicture);
        var file = Path.Combine(_dir, "recording.mp4");
        using var ffmpeg = new FFmpegService(_ffmpeg);
        ffmpeg.Start(FFmpegCommandBuilder.Build(_settings.Current, file, segmentOutput: false,
            audioPipeArgs: new[] { window.AudioArgs }, source: TestSources.Output(0), videoInputArgs: window.VideoArgs));
        await Task.Delay(TimeSpan.FromSeconds(7));
        await ffmpeg.StopAsync(TimeSpan.FromSeconds(10));

        window.AssertInTime(_ffmpeg, file, _out);
        Assert.True(Mp4Duration.TryReadConcatDuration(file, out var length));
        Assert.InRange(length.TotalSeconds, 5.5, 8.5);
    }
}

/// <summary>A captured window that turns white in the moment its sound starts, through the app's own pipes.</summary>
internal sealed class FlashAndBeep : IDisposable
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly VideoPipeService _video;
    private readonly AudioPipeService _audio;

    public string VideoArgs => _video.FFmpegInputArgs;
    public string AudioArgs => _audio.FFmpegInputArgs;

    /// <param name="msPerPicture">How long the pump is held up with every picture.</param>
    public FlashAndBeep(double atSeconds, int msPerPicture)
    {
        _video = new VideoPipeService(160, 90, 60, picture =>
        {
            Array.Fill(picture, _clock.Elapsed.TotalSeconds >= atSeconds ? (byte)255 : (byte)0);
            if (msPerPicture > 0) Thread.Sleep(msPerPicture);
            return true;
        });
        _video.Start();
        var settings = new AppSettings();
        settings.Audio.RecordMicrophone = false;
        settings.Audio.SystemVolume = 1;
        _audio = new AudioPipeService(settings, SystemAudioMode.AllAudio) { CaptureFactory = _ => new Beep(_clock, atSeconds) };
        Assert.True(_audio.Start(), _audio.LastError);
    }

    public void AssertInTime(string ffmpeg, string file, ITestOutputHelper output)
    {
        double flash = Assert.Single(FfRun.FlashOnsets(ffmpeg, file));
        double beep = FfRun.BeepOnsets(ffmpeg, file).First();
        output.WriteLine($"flash at {flash:0.000} s, beep at {beep:0.000} s");
        Assert.InRange(flash - beep, -0.25, 0.25);
    }

    public void Dispose()
    {
        _audio.Dispose();
        _video.Dispose();
    }

    private sealed class Beep(Stopwatch clock, double atSeconds) : IWaveIn
    {
        private volatile bool _running;

        public WaveFormat WaveFormat { get; set; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        public event EventHandler<WaveInEventArgs>? DataAvailable;
        public event EventHandler<StoppedEventArgs>? RecordingStopped { add { } remove { } }

        public void StartRecording()
        {
            _running = true;
            long next = clock.ElapsedMilliseconds * 48;
            new Thread(() =>
            {
                while (_running)
                {
                    Thread.Sleep(10);
                    for (; next + 480 <= clock.ElapsedMilliseconds * 48; next += 480)
                    {
                        var packet = new byte[480 * 8];
                        for (int i = 0; i < 480; i++)
                        {
                            double t = (next + i) / 48000.0;
                            float value = t < atSeconds ? 0 : (float)(0.5 * Math.Sin(2 * Math.PI * 1000 * t));
                            BitConverter.TryWriteBytes(packet.AsSpan(i * 8), value);
                            BitConverter.TryWriteBytes(packet.AsSpan(i * 8 + 4), value);
                        }
                        DataAvailable?.Invoke(this, new WaveInEventArgs(packet, packet.Length));
                    }
                }
            }) { IsBackground = true }.Start();
        }

        public void StopRecording() => _running = false;
        public void Dispose() => _running = false;
    }
}
