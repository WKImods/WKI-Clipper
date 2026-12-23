using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using WKI_Clipper.Models;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

/// <summary>
/// Windows sets the system clock while the clipper runs (time sync, waking up). The audio stream is measured against real time:
/// a jump must not change how much it owes. Forward it wrote the jump as silence and the sound came late for good, backward it
/// stopped until the clock was back and ffmpeg held the video up for it.
/// </summary>
public sealed class AudioPipeClockTests
{
    private const int JumpAtMs = 1000;
    private const int TotalMs = 2500;

    [Theory]
    [InlineData(4)]
    [InlineData(-60)]   // far more than a busy machine can hold the reader up
    public async Task A_jump_of_the_system_clock_does_not_change_the_amount_of_audio_owed(int jumpSeconds)
    {
        var clock = new JumpingClock();
        var settings = new AppSettings();
        settings.Audio.RecordMicrophone = false;
        using var pipe = new AudioPipeService(settings, SystemAudioMode.AllAudio)
        {
            Clock = clock,
            CaptureFactory = _ => new NumberedCapture(Stopwatch.StartNew(), channel: 0, idle: true)   // nothing plays
        };
        Assert.True(pipe.Start(), pipe.LastError);
        var running = Stopwatch.StartNew();   // before the stream starts: the audio can then never be early
        using var reader = AudioPipeTestReader.Connect(pipe);

        // How long the stream takes for its first 2.5 s: never less than real time, and it does not stand still for the jump.
        double needed = await Task.Factory.StartNew(() =>
        {
            var chunk = new byte[10 * 192];
            for (int ms = 0; ms < TotalMs; ms += 10)
            {
                if (ms == JumpAtMs) clock.Jump = TimeSpan.FromSeconds(jumpSeconds);
                reader.ReadExactly(chunk);
            }
            return running.Elapsed.TotalMilliseconds;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        Assert.True(needed > TotalMs - 300, $"{TotalMs} ms of audio were there after {needed:F0} ms: the jump was written as silence");
        Assert.True(needed < TotalMs + 30_000, $"{TotalMs} ms of audio took {needed:F0} ms: the stream stood still");
    }

    private sealed class JumpingClock : TimeProvider
    {
        public TimeSpan Jump { get; set; }
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Jump;
    }
}
