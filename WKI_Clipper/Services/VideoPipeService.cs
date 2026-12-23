using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;

namespace WKI_Clipper.Services;

/// <summary>
/// Pumps the latest <see cref="WgcWindowCapture"/> frame to ffmpeg through a
/// named pipe, one BGRA picture per slot of the set frame rate. WGC delivers
/// frames only when the content changes, so a deadline-paced writer duplicates
/// the latest frame when nothing new arrived. Deadlines are absolute (slot / fps
/// against one stopwatch), so timing jitter never accumulates into A/V drift.
/// <para>
/// Every picture says which slot it belongs to (IVF, the simplest container ffmpeg reads from a pipe). With raw pictures
/// ffmpeg counted: next to a game that takes the CPU 11 pictures per second got through, 60 of them still made one second,
/// and the picture ran away from the sound. The slots come from the stopwatch, like the time of the sound: ffmpeg's own
/// -use_wallclock_as_timestamps follows the time of day, and Windows sets that one while we record.
/// </para>
/// </summary>
public sealed class VideoPipeService : IDisposable
{
    /// <summary>A pump that is late by no more than this catches up; a hiccup leaves no hole.</summary>
    private static readonly TimeSpan CatchUp = TimeSpan.FromMilliseconds(50);

    private readonly int _width, _height, _fps;
    private readonly Func<byte[], bool> _copyLatest;
    private readonly string _pipeName;
    private NamedPipeServerStream? _server;
    private CancellationTokenSource? _cts;
    private Task? _pumpTask;

    public bool IsRunning { get; private set; }

    /// <summary>
    /// -fpsprobesize 0: the frame rate is the one in the header. Above 100 fps ffmpeg would measure it with the first 20
    /// pictures instead, throw those away, and take a slow start for the rate of the stream.
    /// </summary>
    public string FFmpegInputArgs => $"-fpsprobesize 0 -f ivf -c:v rawvideo -i \"\\\\.\\pipe\\{_pipeName}\"";

    public VideoPipeService(WgcWindowCapture capture, int fps)
        : this(capture.Width, capture.Height, fps, capture.TryCopyLatest)
    {
    }

    /// <summary>Test seam: the pictures of any source. It fills the given BGRA picture, or returns false to leave the last one.</summary>
    internal VideoPipeService(int width, int height, int fps, Func<byte[], bool> copyLatest)
    {
        (_width, _height) = (width, height);
        _copyLatest = copyLatest;
        _fps = Math.Max(1, fps);
        _pipeName = "WKI_Clipper_Video_" + Guid.NewGuid().ToString("N")[..8];
    }

    public void Start()
    {
        if (IsRunning) return;
        // 4 MiB pipe buffer ≈ a fraction of one 3440×1440 frame — enough to
        // decouple write/read timing without buffering seconds of video.
        _server = new NamedPipeServerStream(
            _pipeName, PipeDirection.Out,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 1 << 22, outBufferSize: 1 << 22);
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        IsRunning = true;
        _pumpTask = Task.Run(() => PumpAsync(ct), ct);
    }

    /// <summary>The slot of the next picture: the one that is due, or the current one when the pump has missed some.</summary>
    internal static long NextSlot(long due, TimeSpan elapsed, int fps)
        => elapsed - TimeSpan.FromSeconds((double)due / fps) > CatchUp ? Math.Max(due, (long)(elapsed.TotalSeconds * fps)) : due;

    /// <summary>The 32 bytes an IVF stream starts with; times count in slots of 1/fps.</summary>
    private byte[] StreamHeader()
    {
        var h = new byte[32];
        "DKIF"u8.CopyTo(h);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(6), (ushort)h.Length);
        "BGRA"u8.CopyTo(h.AsSpan(8));
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(12), (ushort)_width);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(14), (ushort)_height);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(16), _fps);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(20), 1);
        return h;
    }

    private async Task PumpAsync(CancellationToken ct)
    {
        try
        {
            await _server!.WaitForConnectionAsync(ct).ConfigureAwait(false);
            Logger.Info($"Video pipe: ffmpeg connected ({_width}×{_height}@{_fps}, {_width * _height * 4 / 1024} KiB/frame)");

            var frame = new byte[_width * _height * 4]; // starts black until the first WGC frame
            var pictureHeader = new byte[12];          // size, slot
            BinaryPrimitives.WriteInt32LittleEndian(pictureHeader, frame.Length);
            var sw = Stopwatch.StartNew();
            long slot = 0;
            await _server.WriteAsync(StreamHeader(), ct).ConfigureAwait(false);

            while (!ct.IsCancellationRequested && _server.IsConnected)
            {
                slot = NextSlot(slot, sw.Elapsed, _fps);
                double targetMs = slot * 1000.0 / _fps;
                double waitMs = targetMs - sw.Elapsed.TotalMilliseconds;
                if (waitMs > 2)
                    await Task.Delay((int)(waitMs - 1), ct).ConfigureAwait(false);

                _copyLatest(frame); // false → previous content is duplicated
                BinaryPrimitives.WriteInt64LittleEndian(pictureHeader.AsSpan(4), slot);
                await _server.WriteAsync(pictureHeader, ct).ConfigureAwait(false);
                await _server.WriteAsync(frame.AsMemory(), ct).ConfigureAwait(false);
                slot++;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            // Pipe broken = ffmpeg went away (stop/restart) — routine during teardown.
            if (!(_cts?.IsCancellationRequested ?? true))
                Logger.Warn("Video pipe pump ended: " + ex.Message);
        }
    }

    public void Dispose()
    {
        IsRunning = false;
        try { _cts?.Cancel(); } catch { }
        try { _server?.Dispose(); } catch { }
        _server = null;
        _cts?.Dispose();
        _cts = null;
    }
}
