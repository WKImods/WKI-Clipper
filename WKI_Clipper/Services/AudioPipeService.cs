using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using WKI_Clipper.Models;

namespace WKI_Clipper.Services;

/// <summary>
/// Captures system audio (WASAPI loopback) and microphone in-process via NAudio,
/// mixes both to a single s16le 48 kHz stereo stream, and writes the result into
/// a named pipe that FFmpeg reads as a raw PCM input.
///
/// Each source (mic / system) is initialised independently. If one fails the
/// other is still used. Only if BOTH fail does the service report "no audio".
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AudioPipeService : IDisposable
{
    public const int TargetSampleRate = 48000;
    public const int TargetChannels = 2;
    private const int SourceBufferSeconds = 5;

    public string FFmpegInputArgs =>
        $"-f s16le -ar {TargetSampleRate} -ac {TargetChannels} -i \"\\\\.\\pipe\\{_pipeName}\"";

    public bool IsRunning { get; private set; }
    public bool MicActive { get; private set; }
    public bool SystemActive { get; private set; }
    public event Action<string>? SourceFailed;
    public string? LastError { get; private set; }

    /// <summary>Test seam: stands in for the WASAPI capture of the microphone (true) or the system sound (false).</summary>
    internal Func<bool, IWaveIn>? CaptureFactory { get; init; }

    /// <summary>
    /// The writer measures time by the timestamps of this clock, never by the time of day: Windows sets that one while we run, and
    /// ffmpeg's screen capture does not follow it.
    /// </summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    private readonly string _pipeName;
    private NamedPipeServerStream? _server;
    private IWaveIn? _sysCapture;
    private IWaveIn? _micCapture;
    private BufferedWaveProvider? _sysBuf;
    private BufferedWaveProvider? _micBuf;
    private CancellationTokenSource? _cts;
    private Task? _connectTask;

    private readonly bool _wantMic;
    private readonly bool _wantSys;
    private long _sysBytesIn;
    private long _micBytesIn;
    private long _bytesPumped;

    private long _lastStatsLog;
    private readonly string? _micDeviceName;
    private readonly string? _sysDeviceName;
    private readonly float _micVolume;
    private readonly float _sysVolume;
    private readonly SystemAudioMode _sysMode;
    private readonly int? _gamePid;
    private readonly bool _reportsClockJumps;

    /// <param name="sysMode">
    /// How to capture system audio, decided by the caller via
    /// <see cref="CaptureTargetResolver"/>. Process = loopback of <paramref name="gamePid"/>.
    /// This is independent of the "System-Sound" checkbox, so game-only audio works
    /// even when desktop loopback is off.
    /// </param>
    public AudioPipeService(AppSettings settings, SystemAudioMode sysMode, int? gamePid = null,
        AudioSourceMask mask = AudioSourceMask.Both)
    {
        // The mask restricts which sources this pipe opens — used to split mic and
        // system onto their own pipes for the separate-mic-track feature. It ONLY
        // gates source creation; the mixing/pacing writer loop is untouched.
        bool allowMic = mask != AudioSourceMask.SystemOnly;
        bool allowSys = mask != AudioSourceMask.MicOnly;
        _wantMic = allowMic && settings.Audio.RecordMicrophone && !string.IsNullOrWhiteSpace(settings.Audio.MicDeviceId);
        _sysMode = allowSys ? sysMode : SystemAudioMode.None;
        _wantSys = _sysMode != SystemAudioMode.None;
        _micDeviceName = settings.Audio.MicDeviceId;
        _sysDeviceName = settings.Audio.SystemDeviceId;
        _micVolume = (float)Math.Clamp(settings.Audio.MicVolume, 0.0, 8.0);
        _sysVolume = (float)Math.Clamp(settings.Audio.SystemVolume, 0.0, 8.0);
        _gamePid = gamePid;
        _reportsClockJumps = mask != AudioSourceMask.MicOnly;   // of two separate pipes one is enough
        _pipeName = "WKI_Clipper_Audio_" + Guid.NewGuid().ToString("N").Substring(0, 8);
    }

    public bool HasAnyAudio() => _wantMic || _wantSys;

    /// <summary>
    /// Returns true if at least one capture is active and the pipe is ready.
    /// Returns false if both captures failed — caller should then build the
    /// ffmpeg command WITHOUT the pipe input so recording still works.
    /// </summary>
    public bool Start()
    {
        if (!HasAnyAudio())
        {
            Logger.Info("AudioPipeService.Start: no audio sources enabled, skipping");
            return false;
        }
        if (IsRunning) return true;

        // Pipe server — SMALL buffer (~170 ms of audio). A large buffer (1 MB)
        // means up to 5 seconds of PCM sitting in the pipe waiting for ffmpeg
        // to drain, which manifests as audio-behind-video drift in the output.
        // 32 KB = 32768 / (48000 × 2 × 2) ≈ 170 ms worst case.
        const int pipeBuf = 32 * 1024;
        _server = new NamedPipeServerStream(
            _pipeName, PipeDirection.Out,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: pipeBuf, outBufferSize: pipeBuf);

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        using var enumerator = new MMDeviceEnumerator();

        // System loopback — try independently of mic
        if (_wantSys)
        {
            Logger.Info($"AudioPipe: sysMode={_sysMode}, gamePid={_gamePid?.ToString() ?? "null"}");
            var created = CreateSystemCapture(_sysMode, _gamePid);
            if (created is { } c)
            {
                lock (_srcLock)
                {
                    _sysCapture = c.capture;
                    _sysBuf = c.buf;
                    SystemActive = true;
                    try { c.capture.StartRecording(); }
                    catch (Exception ex)
                    {
                        SystemActive = false;
                        _sysCapture = null;
                        _sysBuf = null;
                        LastError = ex.Message;
                        c.capture.Dispose();
                    }
                }
            }
            else
            {
                SystemActive = false;
            }
        }

        // Microphone — try independently of system
        if (_wantMic)
        {
            try
            {
                string micName = "test source";
                if (CaptureFactory is not null) _micCapture = CaptureFactory(true);
                else
                {
                    var micDev = FindCapture(enumerator, _micDeviceName)
                                ?? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
                    // Match the sys capture cadence — NAudio default is 100 ms
                    // event period for WasapiCapture, which together with the
                    // ~10 ms loopback period creates a stuttering Math.Max
                    // pattern in the writer. 20 ms matches the sys side.
                    _micCapture = new WasapiCapture(micDev, useEventSync: true, audioBufferMillisecondsLength: 20);
                    micName = micDev.FriendlyName;
                }
                _micBuf = CreateSourceBuffer(_micCapture.WaveFormat);
                _micCapture.DataAvailable += (_, e) =>
                {
                    if (e.BytesRecorded > 0)
                    {
                        _micBuf.AddSamples(e.Buffer, 0, e.BytesRecorded);
                        Interlocked.Add(ref _micBytesIn, e.BytesRecorded);


                    }
                };
                MicActive = true;
                _micCapture.RecordingStopped += (sender, args) => CaptureStopped(sender, args, true);
                _micCapture.StartRecording();
                Logger.Info($"Audio mic capture started: {micName} | {_micCapture.WaveFormat} | vol={_micVolume:F2}");
            }
            catch (Exception ex)
            {
                Logger.Error("Microphone capture init failed", ex);
                LastError = "Mic: " + ex.Message;
                _micCapture?.Dispose(); _micCapture = null;
                _micBuf = null;
                MicActive = false;
            }
        }

        // If both failed, tear everything down and signal failure.
        if (!MicActive && !SystemActive)
        {
            Logger.Error("AudioPipeService: both captures failed, no audio will be recorded.");
            try { _server?.Dispose(); } catch { }
            _server = null;
            return false;
        }

        IsRunning = true;
        _lastStatsLog = Clock.GetTimestamp();
        _connectTask = Task.Run(() => RunWriterAsync(ct), ct);
        return true;
    }

    private async Task RunWriterAsync(CancellationToken ct)
    {
        try
        {
            await _server!.WaitForConnectionAsync(ct).ConfigureAwait(false);

            // Drop pre-roll (audio captured between Start() and pipe connect —
            // otherwise the writer pumps stale samples at output time 0).
            int dropMs = _sysBuf is null ? 0 : (int)(_sysBuf.BufferedDuration.TotalMilliseconds);
            int dropMsMic = _micBuf is null ? 0 : (int)(_micBuf.BufferedDuration.TotalMilliseconds);
            _sysBuf?.ClearBuffer();
            _micBuf?.ClearBuffer();
            Logger.Info($"Audio pipe: ffmpeg connected. Flushed pre-roll: sys={dropMs}ms mic={dropMsMic}ms");

            BuildProviders();
            if (_sysProvider is null && _micProvider is null)
            {
                Logger.Warn("Audio pipe: no source providers — exiting writer task");
                return;
            }

            // 10 ms chunks — small enough that callback-timing jitter doesn't
            // manifest as audible gaps, large enough to keep loop overhead low.
            const int TICK_FRAMES   = TargetSampleRate / 100;          // 480
            const int TICK_SAMPLES  = TICK_FRAMES * TargetChannels;    // 960 floats

            var sysFloatBuf = new float[TICK_SAMPLES];
            var micFloatBuf = new float[TICK_SAMPLES];
            var byteBuf = new byte[TICK_SAMPLES * 2];

            long lastTrimCheck = Clock.GetTimestamp();
            var clockJumps = new ClockJumpWatch(Clock);
            var report = new AudioPipeReport();

            // Real-time anchor for the silence pacing below: how much audio the
            // stream SHOULD contain by now vs. how much we actually wrote.
            long streamStart = Clock.GetTimestamp();
            long framesWritten = 0;

            while (!ct.IsCancellationRequested && _server.IsConnected)
            {
                // Snapshot the providers each tick — SwapSystemSource can replace
                // them at any time; one 10 ms tick on the outgoing pair is
                // inaudible. hasPrimary is therefore dynamic too (a swap can add
                // or remove the system source mid-run).
                // Drift check every 500 ms so a buffer that creeps past the threshold
                // gets trimmed promptly. Runs at the TOP of the loop so it still
                // happens while the sources are idle (the silence path below
                // continues, and a buffer must not be able to grow unwatched).
                if (Clock.GetElapsedTime(lastTrimCheck).TotalSeconds >= 0.5)
                {
                    lastTrimCheck = Clock.GetTimestamp();
                    if (clockJumps.Check() is { } jump && _reportsClockJumps)
                        Logger.Info($"The system clock was set {(jump > TimeSpan.Zero ? "forward" : "back")} by {Math.Abs(jump.TotalMilliseconds):F0} ms - the audio keeps its own time");
                    BufferedWaveProvider? sb, mb;
                    long restFrames;
                    lock (_srcLock)
                    {
                        sb = _sysBuf;
                        mb = _micBuf;
                        restFrames = (_sysProvider as SwappedSourceProvider)?.RestFrames ?? 0;
                    }
                    long owedFrames = AudioPacing.DeficitFrames(
                        Clock.GetElapsedTime(streamStart), framesWritten, TargetSampleRate);
                    TrimIfStale(sb, "sys", owedFrames - restFrames, report);   // the rest of a swapped source pays its part of the debt
                    TrimIfStale(mb, "mic", owedFrames, report);
                }

                // Also at the top, so it keeps being reported while idle.
                var sinceStats = Clock.GetElapsedTime(_lastStatsLog);
                if (sinceStats >= AudioPipeReport.Interval)
                {
                    _lastStatsLog = Clock.GetTimestamp();
                    Logger.Info(report.Line(sinceStats, Interlocked.Exchange(ref _sysBytesIn, 0),
                        Interlocked.Exchange(ref _micBytesIn, 0), Interlocked.Exchange(ref _bytesPumped, 0)));
                }

                ISampleProvider? sysP, micP;
                lock (_srcLock) { sysP = _sysProvider; micP = _micProvider; }

                // When both sources are active, the system loopback is the
                // primary clock source. Its WdlResamplingSampleProvider (96→48 kHz)
                // sometimes returns fewer samples than TICK_SAMPLES in one go
                // because of internal filter state. If the mic provider (no
                // resampler) were allowed to return MORE samples via Math.Max, it
                // would force-pad the system portion with silence and overproduce
                // output. Fix: read mic in lockstep with sys.
                bool hasPrimary = sysP != null;

                int sysRead = sysP?.Read(sysFloatBuf, 0, TICK_SAMPLES) ?? 0;
                int micRead = 0;

                // Wall-clock budget: how much audio the stream still owes. Used both
                // to bound the mic when it has to carry a tick alone and to pace the
                // silence fallback below.
                long deficitFrames = AudioPacing.DeficitFrames(
                    Clock.GetElapsedTime(streamStart), framesWritten, TargetSampleRate);
                report.Behind(deficitFrames);

                if (micP != null)
                {
                    if (hasPrimary && sysRead > 0)
                    {
                        // Mic reads at most what sys produced — stays in lockstep.
                        micRead = micP.Read(micFloatBuf, 0, sysRead);
                    }
                    else if (!hasPrimary)
                    {
                        // Mic-only mode: mic drives the timeline itself.
                        micRead = micP.Read(micFloatBuf, 0, TICK_SAMPLES);
                    }
                    else
                    {
                        // System source exists but delivered nothing — the render
                        // device is idle (nothing playing). Skipping the mic here
                        // would write silence OVER live speech and let _micBuf
                        // overflow, so the mic carries this tick instead. It is
                        // capped by the wall-clock deficit, which is what stops the
                        // old "mic drives the length" overproduction from returning.
                        int allowed = AudioPacing.MicAllowanceSamples(deficitFrames, TargetChannels, TICK_SAMPLES);
                        if (allowed > 0) micRead = micP.Read(micFloatBuf, 0, allowed);
                    }
                }

                int read = Math.Max(sysRead, micRead);
                if (read == 0)
                {
                    // Nothing captured. This is NORMAL: WASAPI loopback delivers no
                    // data at all while the render device is idle (nothing playing),
                    // and with the mic off that starves the pipe completely — ffmpeg
                    // then waits forever for audio and never finalises the file.
                    //
                    // Emit silence, but paced by the WALL CLOCK: only as much as real
                    // time has advanced beyond what we already wrote. That keeps A/V
                    // in sync and — unlike the old ReadFully=true behaviour, which
                    // pumped silence as fast as the loop could spin and pushed real
                    // audio seconds late — it can never overproduce.
                    //
                    // 2 ticks of slack so normal capture jitter doesn't inject silence
                    // that the late real samples would then have to queue behind.
                    int silenceFrames = AudioPacing.SilenceFramesToWrite(deficitFrames, TICK_FRAMES);
                    if (silenceFrames > 0)
                    {
                        int silenceBytes = silenceFrames * TargetChannels * 2;
                        Array.Clear(byteBuf, 0, silenceBytes);
                        await _server.WriteAsync(byteBuf.AsMemory(0, silenceBytes), ct).ConfigureAwait(false);
                        framesWritten += silenceFrames;
                        Interlocked.Add(ref _bytesPumped, silenceBytes);
                        report.Silence(silenceFrames);
                    }
                    else
                    {
                        await Task.Delay(1, ct).ConfigureAwait(false);
                    }
                    continue;
                }

                for (int i = 0; i < read; i++)
                {
                    float s = i < sysRead ? sysFloatBuf[i] : 0f;
                    float m = i < micRead ? micFloatBuf[i] : 0f;
                    float v = s + m;
                    if (v > 1f) v = 1f;
                    else if (v < -1f) v = -1f;
                    short val = (short)(v * 32767f);
                    byteBuf[2 * i] = (byte)(val & 0xFF);
                    byteBuf[2 * i + 1] = (byte)((val >> 8) & 0xFF);
                }

                await _server.WriteAsync(byteBuf.AsMemory(0, read * 2), ct).ConfigureAwait(false);
                Interlocked.Add(ref _bytesPumped, read * 2);
                framesWritten += read / TargetChannels;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsReaderGone(ex))
        {
            // ffmpeg ended (a run ended on a mode switch or the lock screen, a crash): its end of the pipe is closed. Expected,
            // and the exit itself is handled and logged by the buffer - no error with a stack trace on every mode switch.
            Logger.Info("Audio pipe: ffmpeg closed its end - the writer stops");
        }
        catch (Exception ex)
        {
            Logger.Error("Audio pipe writer failed", ex);
            if (!ct.IsCancellationRequested)
            {
                LastError = ex.Message;
                SourceFailed?.Invoke(ex.Message);
            }
        }
    }

    /// <summary>A write failed because the reader (ffmpeg) closed the pipe ("Pipe is broken" and friends are IOExceptions).</summary>
    internal static bool IsReaderGone(Exception ex) => ex is IOException;

    internal static void TrimIfStale(BufferedWaveProvider? buf, string tag, long owedFrames, AudioPipeReport report)
    {
        if (buf is null) return;
        var fmt = buf.WaveFormat;
        var ms = buf.BufferedDuration.TotalMilliseconds;
        long staleFrames = AudioPacing.StaleFrames(buf.BufferedBytes / fmt.BlockAlign, owedFrames, fmt.SampleRate);
        if (staleFrames <= 0) return;

        // Whole frames only: a cut inside a frame shifts every following byte, the floats turn into noise and NaN, and the
        // resampler keeps the NaN - the track is silent from then on.
        // BufferedWaveProvider has no "drop oldest" — fake it by reading and discarding.
        var trash = new byte[staleFrames * fmt.BlockAlign];
        buf.Read(trash, 0, trash.Length);
        if (report.Trimmed(tag, ms, staleFrames * 1000 / fmt.SampleRate) is { } line) Logger.Warn(line);
    }

    private ISampleProvider? _sysProvider;
    private ISampleProvider? _micProvider;
    // Guards the (capture, buf, provider) triple against in-place source swaps
    // while the writer thread reads them.
    private readonly object _srcLock = new();

    /// <summary>
    /// Initialises sys and mic sample provider chains. We DELIBERATELY do not
    /// wrap them in a MixingSampleProvider — that gets permanently stuck
    /// returning 0 whenever any input (specifically WdlResamplingSampleProvider)
    /// returns 0 on the first call after a buffer clear. The writer instead
    /// reads from each provider separately and mixes the floats manually.
    /// </summary>
    private void BuildProviders()
    {
        lock (_srcLock)
        {
            if (_sysBuf != null)
                _sysProvider = BuildSysProviderFor(_sysBuf);
            if (_micBuf != null)
            {
                ISampleProvider sp = ToTargetFormat(_micBuf);
                if (Math.Abs(_micVolume - 1.0f) > 0.001f)
                    sp = new VolumeSampleProvider(sp) { Volume = _micVolume };
                _micProvider = sp;
            }
        }
    }

    private ISampleProvider BuildSysProviderFor(BufferedWaveProvider buf)
    {
        ISampleProvider sp = ToTargetFormat(buf);
        if (Math.Abs(_sysVolume - 1.0f) > 0.001f)
            sp = new VolumeSampleProvider(sp) { Volume = _sysVolume };
        return sp;
    }

    /// <summary>
    /// Creates + starts a system-audio capture (process loopback or full render
    /// loopback) together with its own buffer. The DataAvailable closure captures
    /// the LOCAL buffer — after a swap an old capture must never write into the
    /// new source's buffer.
    /// </summary>
    private (IWaveIn capture, BufferedWaveProvider buf)? CreateSystemCapture(SystemAudioMode mode, int? pid)
    {
        try
        {
            IWaveIn cap;
            if (CaptureFactory is not null) cap = CaptureFactory(false);
            else if (mode == SystemAudioMode.Process && pid.HasValue)
            {
                cap = new ProcessLoopbackCapture((uint)pid.Value);
                Logger.Info($"AudioPipe: using ProcessLoopbackCapture for PID {pid.Value}");
            }
            else
            {
                using var enumerator = new MMDeviceEnumerator();
                var sysDev = FindRender(enumerator, _sysDeviceName)
                            ?? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                cap = new WasapiLoopbackCapture(sysDev);
                Logger.Info($"AudioPipe: system loopback on {sysDev.FriendlyName} | {cap.WaveFormat} | vol={_sysVolume:F2}");
            }

            var buf = CreateSourceBuffer(cap.WaveFormat);
            cap.DataAvailable += (_, e) =>
            {
                if (e.BytesRecorded > 0)
                {
                    buf.AddSamples(e.Buffer, 0, e.BytesRecorded);
                    Interlocked.Add(ref _sysBytesIn, e.BytesRecorded);
                }
            };
            cap.RecordingStopped += (sender, args) => CaptureStopped(sender, args, false);
            return (cap, buf);
        }
        catch (Exception ex)
        {
            Logger.Error("System audio capture init failed", ex);
            LastError = "System: " + ex.Message;
            return null;
        }
    }

    /// <summary>
    /// Swaps the SYSTEM audio source in place while the pipe + ffmpeg keep
    /// running. Possible because the pipe name and the s16le/48kHz/stereo output
    /// format are invariant — every source is normalized in the writer. Used when
    /// the capture target's process changes but the video monitor doesn't:
    /// zero video interruption, zero replay-history loss.
    /// </summary>
    public bool SwapSystemSource(SystemAudioMode mode, int? pid)
    {
        if (!IsRunning) return false;

        if (mode == SystemAudioMode.None)
        {
            var removed = _sysCapture;
            lock (_srcLock)
            {
                _sysCapture = null;
                _sysBuf = null;
                _sysProvider = null;
            }
            try { removed?.StopRecording(); } catch { }
            try { removed?.Dispose(); } catch { }
            SystemActive = false;
            Logger.Info("AudioPipe: system source removed (swap → None)");
            return true;
        }

        // Build + start the NEW source first; only then retire the old one, so a
        // failed swap degrades gracefully to the previous source.
        var created = CreateSystemCapture(mode, pid);
        if (created is not { } c)
        {
            Logger.Warn("AudioPipe: source swap failed — keeping previous system source");
            return false;
        }

        var old = _sysCapture;
        var oldBuffer = _sysBuf;
        var oldProvider = _sysProvider;
        bool oldActive = SystemActive;
        lock (_srcLock)
        {
            _sysCapture = c.capture;
            _sysBuf = c.buf;
            var provider = BuildSysProviderFor(c.buf);
            _sysProvider = oldProvider is null || oldBuffer is null
                ? provider
                : new SwappedSourceProvider((oldProvider, oldBuffer), provider);
            SystemActive = true;
            try { c.capture.StartRecording(); }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _sysCapture = old;
                _sysBuf = oldBuffer;
                _sysProvider = oldProvider;
                SystemActive = oldActive;
                c.capture.Dispose();
                return false;
            }
        }
        try { old?.StopRecording(); } catch { }
        try { old?.Dispose(); } catch { }
        Logger.Info($"AudioPipe: system source swapped in place → mode={mode}, pid={pid?.ToString() ?? "null"}");
        return true;
    }



    private void CaptureStopped(object? sender, StoppedEventArgs args, bool microphone)
    {
        lock (_srcLock)
        {
            if (_cts?.IsCancellationRequested != false || sender is null) return;
            if (microphone)
            {
                if (!ReferenceEquals(sender, _micCapture) || !MicActive) return;
                MicActive = false;
            }
            else
            {
                if (!ReferenceEquals(sender, _sysCapture) || !SystemActive) return;
                SystemActive = false;
            }
            LastError = (microphone ? "Microphone" : "System audio") + ": " +
                        (args.Exception?.Message ?? L.T("Quelle beendet", "source stopped"));
        }
        SourceFailed?.Invoke(LastError);
    }

    /// <summary>
    /// Keeps the sound of a source while ffmpeg takes none. A stall longer than the buffer loses the sound on top of it; silence
    /// takes its place in the stream and what follows is back in time.
    /// </summary>
    internal static BufferedWaveProvider CreateSourceBuffer(WaveFormat format) => new(format)
    {
        BufferLength = SourceBufferSeconds * format.SampleRate * format.BlockAlign,   // whole frames: a cut one moves the channels
        DiscardOnBufferOverflow = true,
        ReadFully = false
    };

    internal static ISampleProvider ToTargetFormat(BufferedWaveProvider source)
    {
        IWaveProvider wave = source;
        int channelMask = 0;
        if (source.WaveFormat is WaveFormatExtensible ext)
        {
            var format = ext.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71")
                ? WaveFormat.CreateIeeeFloatWaveFormat(ext.SampleRate, ext.Channels)
                : ext.SubFormat == new Guid("00000001-0000-0010-8000-00aa00389b71")
                    ? new WaveFormat(ext.SampleRate, ext.BitsPerSample, ext.Channels)
                    : throw new NotSupportedException($"Unsupported audio subformat: {ext.SubFormat}");
            wave = new StandardWaveProvider(source, format);
            channelMask = SurroundStereoProvider.ChannelMask(ext);
        }
        ISampleProvider sp = wave.ToSampleProvider();
        if (sp.WaveFormat.Channels == 1) sp = new MonoToStereoSampleProvider(sp);
        else if (sp.WaveFormat.Channels > 2) sp = new SurroundStereoProvider(sp, channelMask);
        if (sp.WaveFormat.SampleRate != TargetSampleRate)
            sp = new BufferedResampler(sp, source);
        return sp;
    }

    private static MMDevice? FindCapture(MMDeviceEnumerator e, string? nameOrId)
    {
        if (string.IsNullOrWhiteSpace(nameOrId)) return null;
        foreach (var d in e.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            if (d.ID == nameOrId || d.FriendlyName == nameOrId) return d;
        return null;
    }

    private static MMDevice? FindRender(MMDeviceEnumerator e, string? nameOrId)
    {
        if (string.IsNullOrWhiteSpace(nameOrId)) return null;
        foreach (var d in e.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            if (d.ID == nameOrId || d.FriendlyName == nameOrId) return d;
        return null;
    }

    public void Stop()
    {
        if (!IsRunning && _server is null && _sysCapture is null && _micCapture is null) return;
        IsRunning = MicActive = SystemActive = false;
        try { _cts?.Cancel(); } catch { }
        try { _sysCapture?.StopRecording(); } catch { }
        try { _micCapture?.StopRecording(); } catch { }
        try { _server?.Dispose(); } catch { }
        try { _sysCapture?.Dispose(); } catch { }
        try { _micCapture?.Dispose(); } catch { }
        _sysCapture = null;
        _micCapture = null;
        _server = null;
        Logger.Info("AudioPipeService stopped.");
    }

    public void Dispose()
    {
        Stop();
        _cts?.Dispose();
    }
}

/// <summary>
/// Resamples only as much as the buffer can feed. Asked for more, the resampler makes up for the missing input with zeros and loses
/// its place: a crackle whenever the writer has read the buffer empty, which it does after every packet.
/// </summary>
internal sealed class BufferedResampler(ISampleProvider source, BufferedWaveProvider buffer) : ISampleProvider
{
    /// <summary>What the resampler reads ahead of the frames it delivers, at any rate.</summary>
    internal const int ReadAheadFrames = 4;

    private readonly WdlResamplingSampleProvider _resampler = new(source, AudioPipeService.TargetSampleRate);

    public WaveFormat WaveFormat => _resampler.WaveFormat;

    public int Read(float[] samples, int offset, int count)
    {
        long available = buffer.BufferedBytes / buffer.WaveFormat.BlockAlign - ReadAheadFrames;
        long frames = Math.Min(count / 2, available * AudioPipeService.TargetSampleRate / buffer.WaveFormat.SampleRate);
        return frames > 0 ? _resampler.Read(samples, offset, (int)frames * 2) : 0;
    }
}

/// <summary>
/// The system source after a swap. What the previous source had delivered and the stream has not taken yet comes first, then the new
/// source - within the same read, because the microphone reads in step with it and a short tick would leave a gap.
/// </summary>
internal sealed class SwappedSourceProvider : ISampleProvider
{
    private readonly ISampleProvider _current;
    // Replaced, never changed: the next swap reads it while the writer drains it. Shrinks with every rest that is through, so
    // neither the buffers nor a chain of swaps stay alive.
    private volatile (ISampleProvider Provider, BufferedWaveProvider Buffer)[] _rests;

    public SwappedSourceProvider((ISampleProvider Provider, BufferedWaveProvider Buffer) previous, ISampleProvider current)
    {
        _current = current;
        var rests = previous.Provider is SwappedSourceProvider swapped
            ? swapped._rests.Append((swapped._current, previous.Buffer))
            : [previous];
        _rests = rests.Where(rest => rest.Buffer.BufferedBytes > 0).ToArray();
    }

    public WaveFormat WaveFormat => _current.WaveFormat;

    public int RestCount => _rests.Length;

    /// <summary>What is left of the previous sources, in frames of the stream.</summary>
    public long RestFrames => _rests.Sum(rest => (long)rest.Buffer.BufferedBytes / rest.Buffer.WaveFormat.BlockAlign
        * AudioPipeService.TargetSampleRate / rest.Buffer.WaveFormat.SampleRate);

    public int Read(float[] buffer, int offset, int count)
    {
        int read = 0;
        while (read < count && _rests.Length > 0)
        {
            int got = _rests[0].Provider.Read(buffer, offset + read, count - read);
            if (got == 0) _rests = _rests[1..];
            read += got;
        }
        return read < count ? read + _current.Read(buffer, offset + read, count - read) : read;
    }
}
