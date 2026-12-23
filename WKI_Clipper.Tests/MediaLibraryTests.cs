using System.IO;
using System.Diagnostics;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

public sealed class MediaLibraryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("wki-gallery-").FullName;

    [Fact]
    public async Task MoreThanTwoHundredCapturesRemainReachableInSizeOrder()
    {
        for (int i = 0; i < 215; i++)
            File.WriteAllBytes(Path.Combine(_root, $"{i:D3}.mp4"), new byte[i]);
        var library = await MediaLibrary.ReadAsync(_root, _root, default);
        var matches = library.Query(MediaFilter.All, null, "", false, MediaSort.Largest, _ => "", _ => false, default);
        Assert.Equal(215, library.Entries.Count);
        Assert.Equal(214L * 215 / 2, library.TotalBytes);
        Assert.Equal(214, matches.Take(40).First().SizeBytes);
        Assert.Equal(0, matches.Skip(200).Last().SizeBytes);
    }

    [Fact]
    public async Task SearchFindsNotesAndPreservesGameAndFavoriteFilters()
    {
        var game = Directory.CreateDirectory(Path.Combine(_root, "My Game")).FullName;
        File.WriteAllText(Path.Combine(game, "Rec_sample.mp4"), "");
        File.WriteAllText(Path.Combine(_root, "sample.gif"), "");
        File.WriteAllText(Path.Combine(_root, "shot.png"), "");
        var library = await MediaLibrary.ReadAsync(_root, _root, default);
        Assert.Single(library.Query(MediaFilter.Recordings, "my game", "boss", true, MediaSort.Newest, _ => "Final Boss", _ => true, default));
    }

    [Fact]
    public async Task ASecondClipOfTheSameSecondIsSortedByItsDateAndNotByItsName()
    {
        var saved = new DateTime(2026, 12, 23, 18, 42, 33, DateTimeKind.Utc);
        void Capture(string name, double secondsLater)
        {
            var path = Path.Combine(_root, name);
            File.WriteAllText(path, "");
            File.SetLastWriteTimeUtc(path, saved.AddSeconds(secondsLater));
        }
        Capture("Clip_2026-12-23_19-42-33 (2).mp4", 0.8);
        Capture("Clip_2026-12-23_19-42-33.mp4", 0.2);
        Capture("Clip_2026-12-23_19-42-34.mp4", 1.5);
        Capture("Clip_2026-12-23_19-42-30.mp4", -3);

        var library = await MediaLibrary.ReadAsync(_root, _root, default);
        var newest = library.Query(MediaFilter.All, null, "", false, MediaSort.Newest, _ => "", _ => false, default).ToList();

        Assert.Equal(new[] { "Clip_2026-12-23_19-42-34.mp4", "Clip_2026-12-23_19-42-33 (2).mp4", "Clip_2026-12-23_19-42-33.mp4", "Clip_2026-12-23_19-42-30.mp4" },
            newest.Select(e => Path.GetFileName(e.Identity.Path)));
        Assert.All(newest, e => Assert.Equal(MediaKind.Clip, e.Kind));
        Assert.Equal(saved.AddSeconds(0.8).ToLocalTime(), newest[1].CreatedAt);
    }

    [Fact]
    public void ReplacingARequestCancelsAndInvalidatesItsPredecessor()
    {
        var session = new GalleryLoadSession();
        var old = session.Begin();
        var latest = session.Begin();
        Assert.True(old.IsCancellationRequested);
        Assert.False(session.IsCurrent(old));
        Assert.True(session.IsCurrent(latest));
        session.Cancel();
        Assert.False(session.IsCurrent(latest));
    }

    [Fact]
    public async Task PreviewCacheSeparatesFileVersionsAndEvictsLeastRecentlyUsedBytes()
    {
        int calls = 0;
        var service = new MediaPreviewService((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new MediaPreview(null, [1, 2, 3]));
        }, budget: 6);
        var first = new MediaIdentity("video.mp4", 100, new DateTime(123));
        var replaced = first with { LastWriteUtc = new DateTime(124) };
        var other = first with { Path = "other.mp4" };
        await service.GetAsync(first, default);
        await service.GetAsync(replaced, default);
        await service.GetAsync(first, default);
        await service.GetAsync(other, default);
        Assert.Equal(3, calls);
        await service.GetAsync(replaced, default);
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task UnavailablePreviewCanBeRetriedForTheSameFileIdentity()
    {
        int attempts = 0;
        var service = new MediaPreviewService((_, _) => Task.FromResult(++attempts == 1
            ? new MediaPreview(null, null)
            : new MediaPreview(null, [42])));
        var identity = new MediaIdentity("clip.mp4", 100, DateTime.UnixEpoch);

        Assert.Null((await service.GetAsync(identity, CancellationToken.None)).Png);
        Assert.NotNull((await service.GetAsync(identity, CancellationToken.None)).Png);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task CancelledDecodeCannotPopulateTheCacheAndOnlyOneDecoderRunsAtATime()
    {
        int calls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new MediaPreviewService(async (_, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                started.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            return new MediaPreview(null, [42]);
        });
        var identity = new MediaIdentity("video.mp4", 100, new DateTime(123));
        using var cancel = new CancellationTokenSource();
        var obsolete = service.GetAsync(identity, cancel.Token);
        await started.Task;
        var current = service.GetAsync(identity, default);
        Assert.Equal(1, calls);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => obsolete);
        Assert.Equal(new byte[] { 42 }, (await current).Png);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("video.mp4", 320, 180, false)]
    [InlineData("image.png", 640, 360, true)]
    [InlineData("image.jpeg", 640, 360, true)]
    [InlineData("animation.gif", 320, 180, false)]
    public async Task BundledCompatibleDecoderReturnsRealFrameAndMetadata(string fileName, int width, int height, bool largePreview)
    {
        var ffmpeg = FFmpegTestSupport.Find();
        if (ffmpeg is null) return;
        var path = Path.Combine(_root, fileName);
        var args = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
        };
        foreach (var argument in new[]
        {
            "-nostdin", "-v", "error", "-f", "lavfi", "-i", $"testsrc2=size={width}x{height}:rate=5",
            "-frames:v", fileName.EndsWith(".mp4") || fileName.EndsWith(".gif") ? "5" : "1",
            "-threads", "1", path
        }) args.ArgumentList.Add(argument);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var process = Process.Start(args)!;
        using var killOnTimeout = timeout.Token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
        });
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        Assert.True(process.ExitCode == 0, await errors);

        var input = new FileInfo(path);
        var service = new MediaPreviewService(ffmpeg);
        var preview = await service.GetAsync(new MediaIdentity(path, input.Length, input.LastWriteTimeUtc, largePreview), timeout.Token);
        Assert.NotNull(preview.Png);
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, preview.Png.Take(8));
        Assert.NotNull(preview.Probe);
        Assert.Equal(width, preview.Probe.Width);
        Assert.Equal(height, preview.Probe.Height);
        if (fileName.EndsWith(".mp4")) Assert.Equal(TimeSpan.FromSeconds(1), preview.Probe.Duration);
    }

    [Fact]
    public async Task MissingOrDamagedMediaReturnsUnavailablePreview()
    {
        var ffmpeg = FFmpegTestSupport.Find();
        if (ffmpeg is null) return;
        var path = Path.Combine(_root, "bad.mp4");
        var service = new MediaPreviewService(ffmpeg);
        var missing = await service.GetAsync(new MediaIdentity(path, 0, DateTime.UnixEpoch), default);
        Assert.Equal(new MediaPreview(null, null), missing);
        File.WriteAllText(path, "broken video");
        var damaged = await service.GetAsync(new MediaIdentity(path, 12, File.GetLastWriteTimeUtc(path)), default);
        Assert.Equal(new MediaPreview(null, null), damaged);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
