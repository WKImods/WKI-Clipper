using System;
using System.Collections.Generic;
using NAudio.Wave;
using WKI_Clipper.Models;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

/// <summary>
/// Which ending source counts as a failure: the one that is recorded right now. A source that was swapped out, removed or
/// never started ends too - reporting that would restart the buffer for nothing.
/// </summary>
public sealed class AudioPipeSourceFailedTests
{
    /// <summary>Delivers nothing; reports its end as WASAPI does, also when the pipe itself stops it.</summary>
    private sealed class EndingCapture(bool fails = false) : IWaveIn
    {
        public WaveFormat WaveFormat { get; set; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        public event EventHandler<WaveInEventArgs>? DataAvailable { add { } remove { } }
        public event EventHandler<StoppedEventArgs>? RecordingStopped;
        public void StartRecording()
        {
            if (fails) throw new InvalidOperationException("the device is busy");
        }
        public void End(string? error = null)
            => RecordingStopped?.Invoke(this, new StoppedEventArgs(error is null ? null : new InvalidOperationException(error)));
        public void StopRecording() => End();
        public void Dispose() { }
    }

    private static (AudioPipeService Pipe, List<string> Failures) Start(Func<bool, IWaveIn> factory, bool microphone = false)
    {
        var settings = new AppSettings();
        settings.Audio.RecordMicrophone = microphone;
        if (microphone) settings.Audio.MicDeviceId = "test microphone";
        var pipe = new AudioPipeService(settings, SystemAudioMode.AllAudio) { CaptureFactory = factory };
        var failures = new List<string>();
        pipe.SourceFailed += failures.Add;
        Assert.True(pipe.Start(), pipe.LastError);
        return (pipe, failures);
    }

    [Fact]
    public void Only_the_source_in_use_reports_its_end_after_a_swap_and_only_once()
    {
        EndingCapture old = new(), next = new();
        var sources = new Queue<EndingCapture>([old, next]);
        var (pipe, failures) = Start(_ => sources.Dequeue());
        using var _ = pipe;

        Assert.True(pipe.SwapSystemSource(SystemAudioMode.AllAudio, null));   // stops the old one, which reports its end
        old.End("gone");                                                     // and once more, late
        Assert.Empty(failures);
        Assert.True(pipe.SystemActive);

        next.End("unplugged");
        next.End("unplugged");
        Assert.Equal("System audio: unplugged", Assert.Single(failures));
        Assert.False(pipe.SystemActive);
    }

    [Fact]
    public void After_a_failed_swap_the_old_source_is_still_the_one_that_counts()
    {
        EndingCapture old = new(), broken = new(fails: true);
        var sources = new Queue<EndingCapture>([old, broken]);
        var (pipe, failures) = Start(_ => sources.Dequeue());
        using var _ = pipe;

        Assert.False(pipe.SwapSystemSource(SystemAudioMode.AllAudio, null));
        broken.End("never ran");
        Assert.Empty(failures);
        Assert.True(pipe.SystemActive);

        old.End("unplugged");
        Assert.Equal("System audio: unplugged", Assert.Single(failures));
    }

    [Fact]
    public void Removing_the_game_sound_or_stopping_the_pipe_is_no_failure()
    {
        EndingCapture system = new(), microphone = new();
        var (pipe, failures) = Start(isMicrophone => isMicrophone ? microphone : system, microphone: true);
        using var _ = pipe;

        Assert.True(pipe.SwapSystemSource(SystemAudioMode.None, null));
        Assert.Empty(failures);

        pipe.Stop();
        Assert.Empty(failures);
    }

    [Fact]
    public void A_lost_microphone_is_reported_by_name()
    {
        EndingCapture system = new(), microphone = new();
        var (pipe, failures) = Start(isMicrophone => isMicrophone ? microphone : system, microphone: true);
        using var _ = pipe;

        microphone.End("unplugged");

        Assert.Equal("Microphone: unplugged", Assert.Single(failures));
        Assert.False(pipe.MicActive);
        Assert.True(pipe.SystemActive);
    }
}
