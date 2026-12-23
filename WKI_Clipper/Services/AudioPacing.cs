using System;

namespace WKI_Clipper.Services;

/// <summary>
/// Wall-clock pacing arithmetic for the audio writer loop. Pulled out of the loop so
/// it can be unit-tested: this is the maths that keeps the pipe alive while the
/// capture sources are idle WITHOUT ever producing audio faster than real time
/// (over-production is what caused the historical "audio seconds behind video" bug).
/// </summary>
internal static class AudioPacing
{
    /// <summary>
    /// How many frames the stream still owes: what wall-clock time says should have
    /// been produced minus what was actually written. Negative = we are ahead.
    /// </summary>
    public static long DeficitFrames(TimeSpan elapsed, long framesWritten, int sampleRate)
        => (long)(elapsed.TotalSeconds * sampleRate) - framesWritten;

    /// <summary>
    /// Frames of silence to inject when NO source produced samples. Returns 0 while
    /// the deficit is within <paramref name="tickFrames"/>*2 so ordinary capture
    /// jitter isn't papered over with silence that real samples would queue behind.
    /// Never returns more than one tick, so silence can only ever track real time.
    /// </summary>
    public static int SilenceFramesToWrite(long deficitFrames, int tickFrames)
    {
        if (tickFrames <= 0) return 0;
        if (deficitFrames < 2L * tickFrames) return 0;
        return (int)Math.Min(deficitFrames, tickFrames);
    }

    /// <summary>
    /// How many SAMPLES the microphone may contribute when it has to carry a tick on
    /// its own because the system source is idle. Bounded by the wall-clock deficit so
    /// the mic can never drive the stream length (the historical mic-stutter bug).
    /// </summary>
    public static int MicAllowanceSamples(long deficitFrames, int channels, int tickSamples)
    {
        if (deficitFrames <= 0 || channels <= 0 || tickSamples <= 0) return 0;
        long allowed = deficitFrames * channels;
        return (int)Math.Clamp(allowed, 0, tickSamples);
    }

    /// <summary>
    /// How many of a source's buffered frames came too late to be used. What the stream still owes (<paramref name="owedFrames"/>,
    /// at 48 kHz) is not among them: while ffmpeg waits for its video it takes no audio, and the buffer then holds exactly the
    /// sound that is missing in the stream - cut it and silence takes its place. Only a backlog more than 150 ms above the debt
    /// delays the sound; it is cut to 80 ms above it.
    /// </summary>
    public static long StaleFrames(long bufferedFrames, long owedFrames, int sourceSampleRate)
    {
        long excess = bufferedFrames - Math.Max(0, owedFrames) * sourceSampleRate / AudioPipeService.TargetSampleRate;
        return excess * 1000 > 150L * sourceSampleRate ? excess - 80L * sourceSampleRate / 1000 : 0;
    }
}

/// <summary>
/// Notices when Windows sets the system clock: it then moves differently from the monotonic one. Compares from call to call, so
/// the slow corrections of a time sync never add up to a jump, and each jump is reported once.
/// </summary>
internal sealed class ClockJumpWatch
{
    private static readonly TimeSpan Threshold = TimeSpan.FromMilliseconds(250);
    /// <summary>Reading both clocks takes no time; when it did, the thread was interrupted in between and the pair says nothing.</summary>
    private static readonly TimeSpan LongestRead = TimeSpan.FromMilliseconds(50);

    private readonly TimeProvider _clock;
    private long _timestamp;
    private DateTimeOffset _systemTime;

    public ClockJumpWatch(TimeProvider clock)
    {
        _clock = clock;
        _timestamp = clock.GetTimestamp();
        _systemTime = clock.GetUtcNow();
    }

    /// <summary>How far the system clock jumped since the last call (negative = back), null when it did not.</summary>
    public TimeSpan? Check()
    {
        long timestamp = _clock.GetTimestamp();
        var systemTime = _clock.GetUtcNow();
        if (_clock.GetElapsedTime(timestamp) > LongestRead) return null;

        var jump = systemTime - _systemTime - _clock.GetElapsedTime(_timestamp, timestamp);
        _timestamp = timestamp;
        _systemTime = systemTime;
        return jump.Duration() > Threshold ? jump : null;
    }
}

/// <summary>
/// What the writer tells the log: one line a minute, and the first trim of a run at once - at two trims a second the rest would
/// push everything else out of the log. Used by the writer alone.
/// </summary>
internal sealed class AudioPipeReport
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    private bool _trimLogged;
    private int _trims;
    private long _trimmedMs;
    private long _silenceFrames;
    private long _behindFrames;

    /// <summary>Silence written because the sources had nothing: expected while the render device is idle.</summary>
    public void Silence(int frames) => _silenceFrames += frames;

    /// <summary>What the stream owes right now; the line names the largest value. High while ffmpeg holds the audio back.</summary>
    public void Behind(long owedFrames) => _behindFrames = Math.Max(_behindFrames, owedFrames);

    /// <summary>Counts a trim; the line to log now, null when it only goes into the next summary.</summary>
    public string? Trimmed(string source, double bufferedMs, long droppedMs)
    {
        _trims++;
        _trimmedMs += droppedMs;
        if (_trimLogged) return null;
        _trimLogged = true;
        return $"Audio drift trimmed: {source} buffer was {bufferedMs:F0} ms, dropped {droppedMs} ms";
    }

    /// <summary>The summary since the last call.</summary>
    public string Line(TimeSpan elapsed, long sysBytes, long micBytes, long outBytes)
    {
        string Rate(long bytes) => $"{bytes / 1024.0 / elapsed.TotalSeconds:F1} KB/s";
        const int framesPerMs = AudioPipeService.TargetSampleRate / 1000;
        string line = $"Audio throughput  ·  sys {Rate(sysBytes)}  ·  mic {Rate(micBytes)}  ·  out {Rate(outBytes)}" +
                      (_silenceFrames > 0 ? $"  ·  silence {_silenceFrames / framesPerMs / elapsed.TotalSeconds:F0} ms/s" : "") +
                      $"  ·  max behind {_behindFrames / framesPerMs} ms" +
                      (_trims > 0 ? $"  ·  trimmed {_trims}x, {_trimmedMs} ms" : "");
        _trims = 0;
        _trimmedMs = _silenceFrames = _behindFrames = 0;
        return line;
    }
}
