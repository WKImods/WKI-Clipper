using System.Diagnostics;
using System.IO;
using System.Text;

namespace WKI_Clipper.Services;

internal sealed record MediaPreview(MediaProbe? Probe, byte[]? Png);

/// <summary>Serializes local decoding across the gallery and preview windows; caches compressed frames in memory.</summary>
internal sealed class MediaPreviewService
{
    private static readonly MediaPreview Unavailable = new(null, null);
    private readonly Func<MediaIdentity, CancellationToken, Task<MediaPreview>> _decode;
    private readonly SemaphoreSlim _decoder = new(1, 1);
    private readonly Dictionary<MediaIdentity, LinkedListNode<(MediaIdentity Key, MediaPreview Value)>> _cache = new();
    private readonly LinkedList<(MediaIdentity Key, MediaPreview Value)> _lru = new();
    private readonly long _budget;
    private long _cachedBytes;

    internal MediaPreviewService(string ffmpegPath) : this((identity, token) => DecodeAsync(ffmpegPath, identity, token)) { }

    internal MediaPreviewService(Func<MediaIdentity, CancellationToken, Task<MediaPreview>> decode, long budget = 16 * 1024 * 1024)
    {
        _decode = decode;
        _budget = budget;
    }

    internal async Task<MediaPreview> GetAsync(MediaIdentity key, CancellationToken token)
    {
        await _decoder.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (_cache.TryGetValue(key, out var hit))
            {
                _lru.Remove(hit);
                _lru.AddFirst(hit);
                return hit.Value.Value;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            MediaPreview result;
            try { result = await _decode(key, timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                // A slow file may become readable later; do not cache timeouts.
                return Unavailable;
            }

            token.ThrowIfCancellationRequested();
            if (result.Probe is null && result.Png is null) return result;
            var bytes = Cost(result);
            if (bytes > _budget) return result;
            while (_lru.Last is { } last && (_cachedBytes + bytes > _budget || _cache.Count >= 512))
            {
                _cachedBytes -= Cost(last.Value.Value);
                _cache.Remove(last.Value.Key);
                _lru.RemoveLast();
            }
            _cache.Add(key, _lru.AddFirst((key, result)));
            _cachedBytes += bytes;
            return result;
        }
        finally { _decoder.Release(); }
    }

    private static long Cost(MediaPreview preview) => preview.Png?.LongLength ?? 0;

    private static async Task<MediaPreview> DecodeAsync(string ffmpegPath, MediaIdentity identity, CancellationToken token)
    {
        var scale = identity.LargePreview ? "1280:720" : "240:144";
        var args = new ProcessStartInfo(ffmpegPath)
        {
            RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true
        };
        foreach (var arg in new[]
        {
            "-nostdin", "-hide_banner", "-nostats", "-threads", "1", "-filter_threads", "1",
            "-protocol_whitelist", "file,pipe", "-format_whitelist", "mov,matroska,webm,gif,png_pipe,jpeg_pipe,image2",
            "-i", identity.Path, "-map", "0:V:0", "-frames:v", "1", "-an",
            "-vf", $"scale={scale}:force_original_aspect_ratio=decrease",
            "-c:v", "png", "-threads", "1", "-f", "image2pipe", "pipe:1"
        }) args.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = args };
        try
        {
            token.ThrowIfCancellationRequested();
            if (!process.Start()) return Unavailable;
            using var killOnCancel = token.Register(() =>
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            });
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }

            var png = ReadBoundedAsync(process.StandardOutput.BaseStream, identity.LargePreview ? 4 * 1024 * 1024 : 192 * 1024, token);
            var stderr = ReadBoundedAsync(process.StandardError.BaseStream, 64 * 1024, token);
            await Task.WhenAll(png, stderr, process.WaitForExitAsync(token)).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var probe = FFmpegProbeParser.Parse(Encoding.UTF8.GetString(await stderr.ConfigureAwait(false)));
            var frame = await png.ConfigureAwait(false);
            return new MediaPreview(probe, process.ExitCode == 0 && frame.Length > 0 ? frame : null);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception
            or InvalidOperationException or FormatException or OverflowException)
        {
            token.ThrowIfCancellationRequested();
            return Unavailable;
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, int maximumBytes, CancellationToken token)
    {
        using var kept = new MemoryStream();
        var buffer = new byte[4096];
        int count;
        while ((count = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            int remaining = maximumBytes - (int)kept.Length;
            if (remaining > 0) kept.Write(buffer, 0, Math.Min(remaining, count));
        }
        return kept.ToArray();
    }
}
