using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

/// <summary>
/// What the disk buffer records when the capture misses pictures: 60 fps footage with a hole of four pictures every third
/// of a second. Without B-frames a hole lies right before every key frame, i.e. at every segment boundary (the worst
/// case). One white picture pair and one beep start together at every full second. With B-frames there are two sound
/// tracks (separate microphone).
/// </summary>
public sealed class SparsePicturesFixture : IDisposable
{
    public const int Seconds = 100;
    public const int Pictures = Seconds * 60 * 16 / 20;

    public string? Ffmpeg { get; } = FFmpegTestSupport.Find();
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "wki_sparse_" + Guid.NewGuid().ToString("N"));

    public SparsePicturesFixture()
    {
        if (Ffmpeg is null) return;
        foreach (bool bframes in new[] { false, true })
        {
            Directory.CreateDirectory(FolderOf(bframes));
            var (code, err) = FfRun.Run(Ffmpeg,
                "-hide_banner -loglevel error " +
                "-f lavfi -i \"color=c=black:s=160x90:r=60,drawbox=x=0:y=0:w=iw:h=ih:color=white:t=fill:enable='lt(mod(t\\,1)\\,0.03)'," +
                "select='lt(mod(n\\,20)\\,16)'\" " +
                "-f lavfi -i \"aevalsrc='if(lt(mod(t,1),0.03),0.8*sin(2*PI*1000*t),0)':s=48000:c=stereo\" " +
                $"-t {Seconds} -map 0:v -map 1:a {(bframes ? "-map 1:a " : "")}-c:v libx264 -preset ultrafast -bf {(bframes ? 2 : 0)} -g 240 -pix_fmt yuv420p -c:a aac -b:a 192k " +
                FFmpegCommandBuilder.SegmentMuxerArgs(5, 0, null) + $"\"{Path.Combine(FolderOf(bframes), "seg_0_%03d.mp4")}\"");
            Assert.True(code == 0 && err.Length == 0, "generator failed: " + err);
        }
    }

    private string FolderOf(bool bframes) => Path.Combine(Dir, bframes ? "b" : "p");
    public List<string> Segments(bool bframes) => FfRun.SegmentsOf(FolderOf(bframes), 0);

    /// <summary>For every picture of the file, in display order: is it a white one?</summary>
    public static List<bool> WhitePictures(string ffmpeg, string file)
    {
        var raw = file + ".gray";
        var (code, err) = FfRun.Run(ffmpeg, $"-hide_banner -loglevel error -y -i \"{file}\" -map 0:v -fps_mode passthrough -vf scale=2:2,format=gray -f rawvideo \"{raw}\"");
        Assert.True(code == 0, err);
        return File.ReadAllBytes(raw).Chunk(4).Select(p => p[0] > 128).ToList();
    }

    public void Dispose()
    {
        try { Directory.Delete(Dir, recursive: true); } catch { }
    }
}

/// <summary>
/// An encoder slightly too slow for the set frame rate used to turn into a slide show on the disk ring: the segment muxer
/// asked ffmpeg for a constant frame rate, so every missing picture was encoded again as a duplicate, which cost the time
/// the next pictures needed. The disk ring now keeps the pictures that were captured, with their own time stamps, and
/// everything that reads a clip has to cope with the holes. All tests return early without an ffmpeg.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SparsePicturesDiskBufferTests : ClipCutFixture, IClassFixture<SparsePicturesFixture>
{
    private const double Frame = 1.0 / 60;
    private readonly SparsePicturesFixture _fx;

    public SparsePicturesDiskBufferTests(SparsePicturesFixture fx) => _fx = fx;

    /// <summary>The complete segments of a running buffer: the last one is still open.</summary>
    private List<string> Complete(bool bframes)
    {
        var files = _fx.Segments(bframes);
        files.RemoveAt(files.Count - 1);
        Assert.True(files.Count >= 10, $"only {files.Count} segments");
        return files;
    }

    private (string Clip, StitchPlan Plan, string Warnings) Stitch(bool bframes)
    {
        var files = Complete(bframes);
        return Stitch(files, files.Count / 2);
    }

    /// <summary>Stitches like F9 does it: two runs with 45 s in between, the second one starts with <paramref name="secondRun"/>.</summary>
    private (string Clip, StitchPlan Plan, string Warnings) Stitch(List<string> files, int secondRun)
    {
        var end = new DateTime(2026, 12, 23, 20, 0, 0, DateTimeKind.Utc);
        var segments = new List<SegmentCandidate>();
        foreach (var f in files)
        {
            Assert.True(Mp4Duration.TryReadConcatDuration(f, out var d));
            if (segments.Count == secondRun) end += TimeSpan.FromSeconds(45);
            end += d;
            segments.Add(new SegmentCandidate(f, 0, end, new FileInfo(f).Length, d));
        }
        var plan = ClipStitcher.Plan(segments, (_, _) => (GapReason.OtherTarget, "x"), (run, _, _, _) => "run " + run);

        Directory.CreateDirectory(Clips);
        var list = Path.Combine(Clips, "list.txt");
        var chapters = Path.Combine(Clips, "chapters.txt");
        File.WriteAllLines(list, ClipStitcher.ConcatListLines(plan.Segments));
        File.WriteAllText(chapters, ClipStitcher.ChapterMetadata(plan.Chapters), new UTF8Encoding(false));
        var clip = Path.Combine(Clips, "Clip_1.mp4");
        var (code, err) = FfRun.Run(_fx.Ffmpeg!, FFmpegCommandBuilder.BuildConcat(list, clip, faststart: false, chaptersFile: chapters));
        Assert.True(code == 0, "concat failed: " + err);
        return (clip, plan, err);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Missing_pictures_are_not_encoded_again_as_duplicates(bool bframes)
    {
        if (_fx.Ffmpeg is null) return;
        Assert.Equal(SparsePicturesFixture.Pictures, _fx.Segments(bframes).Sum(f => Mp4Index.TryRead(f)!.FrameCount));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Picture_and_sound_stay_together_over_all_segments_of_a_clip_with_holes(bool bframes)
    {
        if (_fx.Ffmpeg is null) return;
        var (clip, plan, warnings) = Stitch(bframes);
        Assert.False(Regex.IsMatch(warnings, "onoton", RegexOptions.IgnoreCase), "the muxer repaired time stamps: " + warnings.Split('\n')[0]);

        for (int track = 0; track < (bframes ? 2 : 1); track++)
            AssertInSync(clip, track, 0, plan.TotalDuration.TotalSeconds);
    }

    /// <summary>
    /// The last segment of a stopped run has no successor that could tell its end. The sound of the first run may reach a
    /// little past its last picture, so the seam itself is left out - but nothing of it may be carried into the second run.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Picture_and_sound_are_together_in_both_runs_of_a_clip_over_a_restart(bool bframes)
    {
        if (_fx.Ffmpeg is null) return;
        var stopped = _fx.Segments(bframes);
        var (clip, plan, _) = Stitch(stopped.Concat(Complete(bframes)).ToList(), stopped.Count);
        double seam = plan.Chapters[1].Start.TotalSeconds;

        AssertInSync(clip, 0, 0, seam - 0.5);
        AssertInSync(clip, 0, seam + 0.5, plan.TotalDuration.TotalSeconds);
    }

    /// <summary>One flash and one beep per second between <paramref name="from"/> and <paramref name="to"/>, together and evenly spaced.</summary>
    private void AssertInSync(string clip, int track, double from, double to)
    {
        // The first white picture after black, from the decoded pictures and their own time stamps.
        var times = Mp4Index.TryRead(clip)!.FileSeconds;
        var white = SparsePicturesFixture.WhitePictures(_fx.Ffmpeg!, clip);
        Assert.Equal(times.Length, white.Count);
        var flashes = Enumerable.Range(1, white.Count - 1).Where(i => white[i] && !white[i - 1]).Select(i => times[i])
                                .Where(t => t >= from && t <= to).ToList();
        var pairs = FfRun.Pair(flashes, FfRun.BeepOnsets(_fx.Ffmpeg!, clip, track));
        Assert.True(pairs.Count >= to - from - 3, $"only {pairs.Count} pairs in {to - from:0} s");

        double usual = FfRun.Median(pairs.Select(p => p.Delta));
        double worst = pairs.Max(p => Math.Abs(p.Delta - usual));
        // Flashes are whole seconds apart: a boundary that loses or adds time shows up in every flash behind it.
        double drift = pairs.Max(p => Math.Abs(p.Flash - pairs[0].Flash - Math.Round(p.Flash - pairs[0].Flash)));
        Assert.True(Math.Abs(usual) < 0.030 && worst < 0.010 && drift < 0.005,
            $"track {track}, {from:0}-{to:0} s: sound - picture {usual * 1000:0.0} ms, worst deviation {worst * 1000:0.0} ms, drift {drift * 1000:0.0} ms");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_chapter_of_the_second_run_starts_on_its_first_picture(bool bframes)
    {
        if (_fx.Ffmpeg is null) return;
        var (clip, plan, _) = Stitch(bframes);
        double chapter = plan.Chapters[1].Start.TotalSeconds;
        double nearest = Mp4Index.TryRead(clip)!.FileSeconds.Min(t => Math.Abs(t - chapter));
        Assert.True(nearest < 0.002, $"the nearest picture is {nearest * 1000:0.0} ms away from the chapter");
    }

    [Theory]
    [InlineData(false, CutMode.Fast)]
    [InlineData(false, CutMode.Exact)]
    [InlineData(true, CutMode.Fast)]
    [InlineData(true, CutMode.Exact)]
    public async Task The_editor_cuts_a_clip_with_holes_on_the_picture(bool bframes, CutMode mode)
    {
        if (_fx.Ffmpeg is null) return;
        var (clip, _, _) = Stitch(bframes);
        var index = Mp4Index.TryRead(clip)!;
        var range = new ClipTimeline(index).Resolve(500, 1511, mode);   // 1511: the last picture before a hole
        using var runner = new FFmpegJobRunner(_fx.Ffmpeg, null, PartsFile);
        using var service = new ClipCutService(runner, () => Settings(toasts: false), NewMeta()) { AvailableEncoders = () => new[] { "libx264" } };
        var result = await service.CutAsync(new CutRequest(clip, index, range, mode, false), null, CancellationToken.None);
        Assert.True(result.Succeeded && result.Warning is null, $"{result.Message} {result.Warning} ({result.FrameCount}/{result.ExpectedFrames})");
    }

    [Fact]
    public void A_gif_of_a_clip_with_holes_keeps_its_length()
    {
        if (_fx.Ffmpeg is null) return;
        var (clip, _, _) = Stitch(bframes: false);
        var gif = Path.Combine(Clips, "g.gif");
        var (code, err) = FfRun.Run(_fx.Ffmpeg, FFmpegCommandBuilder.BuildGif(clip, gif, 5, 15, 0));
        Assert.True(code == 0, err);
        var (_, info) = FfRun.Run(_fx.Ffmpeg, $"-hide_banner -i \"{gif}\" -f null -");
        var m = Regex.Match(info, @"Duration: 00:00:(\d+\.\d+)");
        Assert.True(m.Success, info);
        Assert.InRange(double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), 4.7, 5.2);
    }
}
