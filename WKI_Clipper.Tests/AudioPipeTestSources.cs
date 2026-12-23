using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Threading;
using NAudio.Wave;
using WKI_Clipper.Services;

namespace WKI_Clipper.Tests;

/// <summary>48 kHz stereo; one channel carries the running millisecond as its sample value, delivered in 10 ms packets.</summary>
internal sealed class NumberedCapture(Stopwatch clock, int channel, bool idle = false, bool fails = false) : IWaveIn
{
    private volatile bool _running;

    /// <summary>The milliseconds handed over so far. On a busy machine the source itself skips some when it is stopped.</summary>
    public ConcurrentQueue<int> Delivered { get; } = new();

    public WaveFormat WaveFormat { get; set; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
    public event EventHandler<WaveInEventArgs>? DataAvailable;
    public event EventHandler<StoppedEventArgs>? RecordingStopped { add { } remove { } }

    public void StartRecording()
    {
        if (fails) throw new InvalidOperationException("the device is busy");
        _running = true;
        if (idle) return;
        int next = (int)clock.ElapsedMilliseconds / 10;
        new Thread(() =>
        {
            while (_running)
            {
                Thread.Sleep(10);
                for (; _running && next < clock.ElapsedMilliseconds / 10; next++)
                {
                    var packet = new byte[480 * 8];
                    for (int frame = 0; frame < 480; frame++)
                        BitConverter.TryWriteBytes(packet.AsSpan(frame * 8 + channel * 4), (next * 10 + frame / 48 + 1.5f) / 32767f);
                    DataAvailable?.Invoke(this, new WaveInEventArgs(packet, packet.Length));
                    for (int ms = 0; ms < 10; ms++) Delivered.Enqueue(next * 10 + ms + 1);
                }
            }
        }) { IsBackground = true }.Start();
    }

    public void StopRecording() => _running = false;
    public void Dispose() => _running = false;
}

internal static class AudioPipeTestReader
{
    /// <summary>The end ffmpeg would hold.</summary>
    public static NamedPipeClientStream Connect(AudioPipeService pipe)
    {
        var reader = new NamedPipeClientStream(".", pipe.FFmpegInputArgs.Split(@"\\.\pipe\")[1].TrimEnd('"'), PipeDirection.In);
        reader.Connect(10_000);
        return reader;
    }
}
