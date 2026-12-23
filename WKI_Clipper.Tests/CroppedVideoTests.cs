using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WKI_Clipper.Models;
using WKI_Clipper.Services;
using WKI_Clipper.Views;
using Xunit;
using Xunit.Abstractions;
using Size = System.Windows.Size;

namespace WKI_Clipper.Tests;

/// <summary>
/// AMD's HEVC encoder writes whole blocks and says in the file how much of them is picture. WPF ignores that for a clip with
/// limited range: 1920x1080 came out as 1920x1088, with a black or green stripe along the bottom.
/// </summary>
public sealed class CroppedVideoTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(1920, 1088, 1920, 1080, true)]
    [InlineData(3456, 1440, 3440, 1440, true)]
    [InlineData(1408, 768, 1366, 768, true)]
    [InlineData(1983, 1143, 1920, 1080, true)]     // 63 more in both directions
    [InlineData(1920, 1080, 1920, 1080, false)]    // nothing to cut off
    [InlineData(1984, 1080, 1920, 1080, false)]    // 64 and more is no block, but another picture
    [InlineData(1920, 1144, 1920, 1080, false)]
    [InlineData(3840, 2160, 1920, 1080, false)]
    [InlineData(1080, 1920, 1920, 1080, false)]    // turned
    [InlineData(1000, 1020, 1020, 1000, false)]    // turned, and only 20 more in height
    [InlineData(1920, 1072, 1920, 1080, false)]
    [InlineData(0, 0, 1920, 1080, false)]          // not open yet, or closed again
    [InlineData(1920, 1088, 0, 0, false)]          // no mp4, or not readable
    [InlineData(40, 40, 0, 0, false)]
    public void Only_a_few_pixels_too_many_are_a_stripe(int shownW, int shownH, int fileW, int fileH, bool stripe)
        => Assert.Equal(stripe, CroppedVideo.HasStripe(new Size(shownW, shownH), new Size(fileW, fileH)));

    [Theory]
    [InlineData(960, 700, 0, 80, 960, 540)]     // bars above and below
    [InlineData(1200, 540, 120, 0, 960, 540)]   // left and right
    [InlineData(1920, 1080, 0, 0, 1920, 1080)]
    public void The_picture_keeps_the_shape_the_file_says_and_stays_centred(double slotW, double slotH, double x, double y, double w, double h)
    {
        var picture = CroppedVideo.PictureIn(new Size(slotW, slotH), new Size(1920, 1080));
        Assert.Equal((x, y, w, h), (Math.Round(picture.X, 6), Math.Round(picture.Y, 6), Math.Round(picture.Width, 6), Math.Round(picture.Height, 6)));
    }

    /// <summary>The real thing, rendered without a window: a light grey clip whose last row and column must be light grey.</summary>
    [Theory]
    [InlineData("hevc_amf", 1920, 1080)]
    [InlineData("hevc_amf", 3440, 1440)]
    [InlineData("h264_amf", 1920, 1080)]   // never had a stripe: must look as it always did
    public void The_picture_reaches_its_last_row_and_column(string codec, int width, int height)
    {
        if (FFmpegTestSupport.Find() is not { } ffmpeg) return;
        var file = Path.Combine(Path.GetTempPath(), "wki_crop_" + Guid.NewGuid().ToString("N") + ".mp4");
        try
        {
            var settings = new AppSettings();
            settings.Video.Codec = codec;
            settings.Video.Framerate = 30;
            settings.Video.Resolution = ResolutionPreset.Native;
            var (code, err) = FfRun.Run(ffmpeg, FFmpegCommandBuilder.Build(settings, file, segmentOutput: false,
                videoInputArgs: $"-f lavfi -t 1 -i \"color=c=0xC8C8C8:s={width}x{height}:r=30,format=bgra\""), 60);
            if (code != 0) { output.WriteLine($"no {codec} on this machine: {err}"); return; }

            OnWpfThread(async () =>
            {
                var video = new MediaElement
                {
                    LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Manual, ScrubbingEnabled = true, IsMuted = true
                };
                var index = Mp4Index.TryRead(file)!;
                var crop = new CroppedVideo(video) { FileSize = new Size(index.Width, index.Height) };
                var opened = new TaskCompletionSource<bool>();
                video.MediaOpened += (_, _) => opened.TrySetResult(true);
                video.MediaFailed += (_, _) => opened.TrySetResult(false);
                video.Source = new Uri(file);
                video.Play();
                video.Pause();
                if (await Task.WhenAny(opened.Task, Task.Delay(15_000)) != opened.Task || !opened.Task.Result)
                {
                    output.WriteLine("Windows cannot play this clip");
                    return;
                }
                await Task.Delay(500);
                output.WriteLine($"{codec} {width}x{height}: WPF says {video.NaturalVideoWidth}x{video.NaturalVideoHeight}");

                // Scaled down, one to one, and scaled up into the 40 more in height that the editor would fill with black.
                foreach (var scale in new[] { 0.37, 0.5, 1, 1.25 })
                {
                    int w = (int)Math.Round(width * scale), h = (int)Math.Round(height * scale), slotH = h + 40;
                    crop.Measure(new Size(w, slotH));
                    crop.Arrange(new Rect(0, 0, w, slotH));
                    crop.UpdateLayout();
                    var picture = new RenderTargetBitmap(w, slotH, 96, 96, PixelFormats.Pbgra32);
                    picture.Render(crop);
                    var px = new byte[w * slotH * 4];
                    picture.CopyPixels(px, w * 4, 0);
                    int At(int x, int y) => Enumerable.Range(0, 3).Min(c => px[(y * w + x) * 4 + c]);
                    int Green(int x, int y) => px[(y * w + x) * 4 + 1] - px[(y * w + x) * 4 + 2];

                    int top = Enumerable.Range(0, slotH).First(y => At(w / 2, y) > 150);
                    int bottom = Enumerable.Range(0, slotH).Last(y => At(w / 2, y) > 150);
                    int right = Enumerable.Range(0, w).Last(x => At(x, slotH / 2) > 150);
                    string at = $"at {scale}: rows {top}..{bottom}, columns ..{right} of {w}x{slotH}, below {At(w / 2, Math.Min(bottom + 1, slotH - 1))}";
                    output.WriteLine(at);
                    Assert.True(Math.Abs(top - 20) <= 1 && Math.Abs(bottom - (20 + h - 1)) <= 1 && right >= w - 1, at);
                    // Nothing but the background beyond the picture, and no colour in its last rows.
                    for (int y = bottom + 2; y < slotH; y++) Assert.True(px[(y * w + w / 2) * 4 + 3] == 0, $"row {y} is not empty, {at}");
                    for (int d = 0; d < 3; d++)
                        Assert.True(Math.Abs(Green(w / 2, bottom - d)) < 25 && Math.Abs(Green(right - d, slotH / 2)) < 25, $"a coloured edge, {at}");
                }
                video.Close();
            });
        }
        finally { try { File.Delete(file); } catch (IOException) { } }
    }

    private static void OnWpfThread(Func<Task> work)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            _ = Run();
            Dispatcher.Run();

            async Task Run()
            {
                try { await work(); }
                catch (Exception ex) { error = ex; }
                finally { Dispatcher.CurrentDispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "the WPF thread hangs");
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }
}
