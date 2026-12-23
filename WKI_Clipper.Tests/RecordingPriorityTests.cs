using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

/// <summary>
/// Next to a game that keeps every core busy, a recording at Normal priority got 15 of 60 pictures per second through.
/// With a hardware encoder its ffmpeg runs above normal; a CPU encoder must not take the cores from the game.
/// </summary>
public sealed class RecordingPriorityTests
{
    private const string LongRun = "-hide_banner -loglevel error -re -f lavfi -i anullsrc -t 60 -f null -";
    private readonly string? _ffmpeg = FFmpegTestSupport.Find();

    private static Process ProcessOf(FFmpegService service)
        => (Process)typeof(FFmpegService).GetField("_process", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(service)!;

    [Theory]
    [InlineData("h264_amf", true)]
    [InlineData("hevc_amf", true)]
    [InlineData("av1_amf", true)]
    [InlineData("h264_nvenc", true)]
    [InlineData("hevc_nvenc", true)]
    [InlineData("av1_nvenc", true)]
    [InlineData("h264_qsv", true)]
    [InlineData("hevc_qsv", true)]
    [InlineData("libx264", false)]
    [InlineData("libx265", false)]
    public void Only_hardware_encoders_go_above_normal(string codec, bool raised)
        => Assert.Equal(raised ? ProcessPriorityClass.AboveNormal : (ProcessPriorityClass?)null,
            FFmpegCommandBuilder.RecordingPriority(codec));

    [Theory]
    [InlineData("h264_amf", true)]
    [InlineData("libx264", false)]
    public void The_priority_arrives_at_the_running_ffmpeg(string codec, bool raised)
    {
        if (_ffmpeg is null) return;
        using var plain = new FFmpegService(_ffmpeg);
        plain.Start(LongRun);
        using var recording = FFmpegService.ForRecording(codec, _ffmpeg);
        recording.Start(LongRun);

        // Read by its id, the way Task Manager sees it, not from the object that set it.
        using var seen = Process.GetProcessById(ProcessOf(recording).Id);
        using var untouched = Process.GetProcessById(ProcessOf(plain).Id);
        Assert.NotEqual(ProcessPriorityClass.AboveNormal, untouched.PriorityClass);
        Assert.Equal(raised ? ProcessPriorityClass.AboveNormal : untouched.PriorityClass, seen.PriorityClass);
    }

    [Fact]
    public void A_priority_that_cannot_be_set_is_one_warning_and_the_recording_goes_on()
    {
        if (_ffmpeg is null) return;
        const int impossible = 987_654;
        using var recording = new FFmpegService(_ffmpeg) { Priority = (ProcessPriorityClass)impossible };
        string log = File.Exists(Logger.Path) ? LoggerTests.ReadShared(Logger.Path) : "";

        recording.Start(LongRun);

        Assert.True(recording.IsRunning);
        var added = LoggerTests.ReadShared(Logger.Path)[log.Length..].Split('\n').Where(l => l.Contains(impossible.ToString())).ToList();
        Assert.Contains("[WARN]", Assert.Single(added));
    }
}
