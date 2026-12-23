using System;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

/// <summary>
/// Guards the wall-clock pacing maths behind the "keep the pipe alive while idle" fix.
/// The two historical production bugs in this area were both OVER-production (silence
/// pumped faster than real time, and the mic driving the stream length), so most of
/// these tests assert that the helpers refuse to hand out more than real time allows.
/// </summary>
public sealed class AudioPacingTests
{
    private const int SampleRate = 48000;
    private const int Channels = 2;
    private const int TickFrames = SampleRate / 100;      // 480 = 10 ms
    private const int TickSamples = TickFrames * Channels; // 960

    // ---- DeficitFrames ----

    [Fact]
    public void Deficit_is_zero_when_output_matches_the_clock()
        => Assert.Equal(0, AudioPacing.DeficitFrames(TimeSpan.FromSeconds(1), SampleRate, SampleRate));

    [Fact]
    public void Deficit_counts_the_frames_still_owed()
    {
        // 1 s elapsed, only half a second written → 24000 frames behind.
        long d = AudioPacing.DeficitFrames(TimeSpan.FromSeconds(1), SampleRate / 2, SampleRate);
        Assert.Equal(24000, d);
    }

    [Fact]
    public void Deficit_goes_negative_when_ahead_of_the_clock()
    {
        long d = AudioPacing.DeficitFrames(TimeSpan.FromSeconds(1), SampleRate * 2, SampleRate);
        Assert.True(d < 0);
    }

    // ---- SilenceFramesToWrite ----

    [Fact]
    public void No_silence_while_within_the_jitter_slack()
    {
        Assert.Equal(0, AudioPacing.SilenceFramesToWrite(0, TickFrames));
        Assert.Equal(0, AudioPacing.SilenceFramesToWrite(TickFrames, TickFrames));          // 1 tick behind
        Assert.Equal(0, AudioPacing.SilenceFramesToWrite(2 * TickFrames - 1, TickFrames));  // just under
    }

    [Fact]
    public void Silence_starts_once_the_slack_is_exceeded()
        => Assert.Equal(TickFrames, AudioPacing.SilenceFramesToWrite(2 * TickFrames, TickFrames));

    [Fact]
    public void Silence_never_exceeds_one_tick_even_with_a_huge_deficit()
    {
        // A 10-minute deficit must NOT be flushed at once — that is exactly the old
        // "seconds of fake audio" bug. One tick per iteration, paced by the clock.
        int frames = AudioPacing.SilenceFramesToWrite(SampleRate * 600L, TickFrames);
        Assert.Equal(TickFrames, frames);
    }

    [Fact]
    public void Negative_deficit_never_produces_silence()
        => Assert.Equal(0, AudioPacing.SilenceFramesToWrite(-SampleRate, TickFrames));

    [Fact]
    public void Silence_sequence_tracks_real_time_and_cannot_run_ahead()
    {
        // Simulate 1 s of a fully idle device: repeatedly ask for silence and feed the
        // result back, asserting we never write more than the elapsed time allows.
        long written = 0;
        for (int ms = 0; ms <= 1000; ms += 10)
        {
            long deficit = AudioPacing.DeficitFrames(TimeSpan.FromMilliseconds(ms), written, SampleRate);
            written += AudioPacing.SilenceFramesToWrite(deficit, TickFrames);

            long allowedByClock = (long)(ms / 1000.0 * SampleRate);
            Assert.True(written <= allowedByClock,
                $"at {ms} ms: wrote {written} frames but the clock only allows {allowedByClock}");
        }
        // And it must actually keep up (within the 2-tick slack), not stall.
        Assert.True(written >= SampleRate - 2 * TickFrames, $"only wrote {written} frames in 1 s");
    }

    // ---- MicAllowanceSamples ----

    [Fact]
    public void Mic_may_fill_a_full_tick_when_far_enough_behind()
        => Assert.Equal(TickSamples, AudioPacing.MicAllowanceSamples(SampleRate, Channels, TickSamples));

    [Fact]
    public void Mic_allowance_is_capped_at_one_tick()
        => Assert.Equal(TickSamples, AudioPacing.MicAllowanceSamples(SampleRate * 60L, Channels, TickSamples));

    [Fact]
    public void Mic_allowance_scales_with_a_small_deficit()
    {
        // 100 frames behind → 100 frames * 2 channels of samples.
        Assert.Equal(200, AudioPacing.MicAllowanceSamples(100, Channels, TickSamples));
    }

    [Fact]
    public void Mic_gets_nothing_when_not_behind()
    {
        Assert.Equal(0, AudioPacing.MicAllowanceSamples(0, Channels, TickSamples));
        Assert.Equal(0, AudioPacing.MicAllowanceSamples(-500, Channels, TickSamples));
    }

    [Fact]
    public void Degenerate_arguments_are_handled()
    {
        Assert.Equal(0, AudioPacing.SilenceFramesToWrite(10_000, 0));
        Assert.Equal(0, AudioPacing.MicAllowanceSamples(10_000, 0, TickSamples));
        Assert.Equal(0, AudioPacing.MicAllowanceSamples(10_000, Channels, 0));
    }

    // ---- StaleFrames ----

    [Theory]
    [InlineData(150, 0)]     // at the limit
    [InlineData(151, 71)]    // above it: down to 80 ms
    [InlineData(500, 420)]
    public void A_backlog_the_stream_does_not_owe_is_stale_down_to_80_ms(int bufferedMs, int staleMs)
        => Assert.Equal(staleMs * 48, AudioPacing.StaleFrames(bufferedMs * 48, owedFrames: 0, SampleRate));

    [Theory]
    [InlineData(250, 250)]     // ffmpeg took nothing for a while: exactly this is still to be written
    [InlineData(2000, 1900)]
    [InlineData(400, 5000)]    // the source lost sound itself, silence fills the rest later
    public void A_backlog_the_stream_still_owes_is_kept(int bufferedMs, int owedMs)
        => Assert.Equal(0, AudioPacing.StaleFrames(bufferedMs * 48, owedMs * 48, SampleRate));

    [Fact]
    public void Only_what_exceeds_the_debt_is_stale_and_80_ms_stay_on_top()
        => Assert.Equal((900 - 600 - 80) * 48, AudioPacing.StaleFrames(900 * 48, 600 * 48, SampleRate));

    [Fact]
    public void A_stream_ahead_of_the_clock_owes_nothing()
        => Assert.Equal((300 - 80) * 48, AudioPacing.StaleFrames(300 * 48, owedFrames: -SampleRate, SampleRate));

    [Fact]
    public void The_debt_is_counted_in_the_frames_of_the_source()
    {
        // 250 ms at 96 kHz against 250 ms owed at 48 kHz: nothing is stale.
        Assert.Equal(0, AudioPacing.StaleFrames(24000, 12000, sourceSampleRate: 96000));
        Assert.Equal((500 - 250 - 80) * 96, AudioPacing.StaleFrames(48000, 12000, sourceSampleRate: 96000));
    }

    // ---- ClockJumpWatch ----

    [Theory]
    [InlineData(1290)]
    [InlineData(-4000)]
    [InlineData(300)]
    public void A_jump_of_the_system_clock_is_reported_once_with_its_size_and_direction(int jumpMs)
    {
        var clock = new ManualClock();
        var watch = new ClockJumpWatch(clock);
        clock.Pass(500);
        Assert.Null(watch.Check());

        clock.Pass(500, systemMs: 500 + jumpMs);

        Assert.Equal(TimeSpan.FromMilliseconds(jumpMs), watch.Check());
        clock.Pass(500);
        Assert.Null(watch.Check());
    }

    [Fact]
    public void Slow_corrections_of_the_system_clock_are_no_jump_however_far_they_add_up()
    {
        var clock = new ManualClock();
        var watch = new ClockJumpWatch(clock);
        for (int i = 0; i < 7200; i++)
        {
            clock.Pass(500, systemMs: 501);   // 7 s within an hour
            Assert.Null(watch.Check());
        }
    }

    [Fact]
    public void A_thread_interrupted_while_reading_the_clocks_is_no_jump()
    {
        var clock = new ManualClock { PassWhileReadingMs = 400 };
        var watch = new ClockJumpWatch(clock);
        clock.PassWhileReadingMs = 0;
        clock.Pass(500);
        watch.Check();   // whatever the constructor caught
        clock.PassWhileReadingMs = 400;
        clock.Pass(500);
        Assert.Null(watch.Check());
        clock.PassWhileReadingMs = 0;
        clock.Pass(500);
        Assert.Null(watch.Check());
    }

    /// <summary>Both clocks by hand; optionally time passes between reading the one and the other.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private long _ms;
        private DateTimeOffset _system = new(2026, 12, 21, 12, 43, 0, TimeSpan.Zero);

        public int PassWhileReadingMs { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _ms;

        public override DateTimeOffset GetUtcNow()
        {
            Pass(PassWhileReadingMs);
            return _system;
        }

        public void Pass(int ms) => Pass(ms, ms);

        public void Pass(int ms, int systemMs)
        {
            _ms += ms;
            _system = _system.AddMilliseconds(systemMs);
        }
    }
}
