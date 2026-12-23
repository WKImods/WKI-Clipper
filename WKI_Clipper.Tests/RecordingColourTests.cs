using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using WKI_Clipper.Models;
using WKI_Clipper.Services;
using Xunit;
using Xunit.Abstractions;

namespace WKI_Clipper.Tests;

/// <summary>
/// A clip has to show the colours that were on the screen. Up to 0.21.0 the encoder or ffmpeg's automatic conversion picked
/// matrix and range on its own, and the label in the file did not always match: black came out as dark grey.
/// Every recording is BT.709 with limited range now, and says so.
/// </summary>
public sealed class RecordingColourTests : IDisposable
{
    private const string RawPipe = @"-f rawvideo -pixel_format bgra -video_size 3440x1440 -framerate 60 -i ""\\.\pipe\v""";
    private const string Label = "setparams=range=tv:colorspace=bt709:color_primaries=bt709:color_trc=bt709";

    private readonly ITestOutputHelper _out;
    private readonly string? _ffmpeg = FFmpegTestSupport.Find();
    private readonly string _dir = Directory.CreateTempSubdirectory("wki-colour-").FullName;

    public RecordingColourTests(ITestOutputHelper output) => _out = output;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static AppSettings Settings(string codec, ResolutionPreset resolution)
    {
        var s = new AppSettings();
        s.Video.Codec = codec;
        s.Video.Resolution = resolution;
        s.Video.Framerate = 60;
        return s;
    }

    // ---- the command line ----

    [Theory]
    [InlineData("h264_amf", "nv12")]
    [InlineData("hevc_amf", "nv12")]
    [InlineData("av1_amf", "nv12")]
    [InlineData("h264_nvenc", "nv12")]
    [InlineData("hevc_nvenc", "nv12")]
    [InlineData("av1_nvenc", "nv12")]
    [InlineData("h264_qsv", "nv12")]
    [InlineData("hevc_qsv", "nv12")]
    [InlineData("av1_qsv", "nv12")]
    [InlineData("libx264", "yuv420p")]
    [InlineData("libx265", "yuv420p")]
    public void Every_scaled_recording_is_converted_while_scaling(string codec, string format)
    {
        string chain = "scale=1920:1080:force_original_aspect_ratio=decrease:out_color_matrix=bt709:out_range=tv," +
                       $"format={format},pad=1920:1080:(ow-iw)/2:(oh-ih)/2:black,setsar=1,{Label}";
        var s = Settings(codec, ResolutionPreset.FullHD);

        Assert.Contains($"-vf \"hwdownload,format=bgra,{chain}\" -c:v {codec} ",
            FFmpegCommandBuilder.Build(s, "out.mp4", segmentOutput: false, source: TestSources.Output(0)));
        Assert.Contains($"-vf \"{chain}\" -c:v {codec} ",
            FFmpegCommandBuilder.Build(s, "out.mp4", segmentOutput: true, source: TestSources.Output(0), videoInputArgs: RawPipe));
    }

    [Theory]
    [InlineData("h264_nvenc", "nv12")]
    [InlineData("hevc_nvenc", "nv12")]
    [InlineData("av1_nvenc", "nv12")]
    [InlineData("h264_qsv", "nv12")]
    [InlineData("hevc_qsv", "nv12")]
    [InlineData("av1_qsv", "nv12")]
    [InlineData("libx264", "yuv420p")]
    [InlineData("libx265", "yuv420p")]
    public void A_native_recording_is_converted_without_scaling(string codec, string format)
        => AssertNativeChain(codec, $"scale=out_color_matrix=bt709:out_range=tv,format={format},{Label}");

    // AMF converts BGRA itself for next to nothing; the conversion here would more than double the CPU time per picture.
    // It follows the label of the pictures it gets.
    [Theory]
    [InlineData("h264_amf")]
    [InlineData("hevc_amf")]
    [InlineData("av1_amf")]
    public void A_native_AMF_recording_only_tells_the_encoder_what_to_convert_to(string codec)
        => AssertNativeChain(codec, Label);

    private static void AssertNativeChain(string codec, string chain)
    {
        var s = Settings(codec, ResolutionPreset.Native);
        Assert.Contains($"-vf \"hwdownload,format=bgra,{chain}\" -c:v {codec} ",
            FFmpegCommandBuilder.Build(s, "out.mp4", segmentOutput: false, source: TestSources.Output(0)));
        Assert.Contains($"-vf \"{chain}\" -c:v {codec} ",
            FFmpegCommandBuilder.Build(s, "out.mp4", segmentOutput: true, source: TestSources.Output(0), videoInputArgs: RawPipe));
    }

    // ---- real pictures through the real command line ----

    private static readonly (int R, int G, int B)[] Fields =
    {
        (0, 0, 0), (255, 255, 255), (128, 128, 128), (255, 0, 0), (0, 255, 0), (0, 0, 255), (200, 150, 120), (30, 60, 90),
    };

    private static (double Y, double U, double V) Bt709((int R, int G, int B) c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0, y = 0.2126 * r + 0.7152 * g + 0.0722 * b;
        return (16 + 219 * y, 128 + 224 * (b - y) / 1.8556, 128 + 224 * (r - y) / 1.5748);
    }

    public static IEnumerable<object[]> Recordings()
        => from codec in new[] { "libx264", "h264_amf", "hevc_amf", "av1_amf" }
           from resolution in new[] { ResolutionPreset.FullHD, ResolutionPreset.Native }
           from ddagrab in new[] { true, false }
           select new object[] { codec, resolution, ddagrab };

    [Theory]
    [MemberData(nameof(Recordings))]
    public async Task A_recording_shows_the_colours_of_the_screen(string codec, ResolutionPreset resolution, bool ddagrab)
    {
        if (_ffmpeg is null || !await Works(codec)) return;
        // Wider than 16:9 (bars above and below) and a portrait window (bars at the sides; hevc_amf needs 384 pixels).
        foreach (var (width, height) in new[] { (880, 368), (400, 640) })
        {
            var clip = Record(codec, resolution, ddagrab, width, height);

            var stream = FfRun.Run(_ffmpeg, $"-hide_banner -i \"{clip}\"").StdErr.Split('\n').First(l => l.Contains("Video:"));
            Assert.Contains("yuv420p(tv, bt709", stream);

            var (w, h) = resolution == ResolutionPreset.Native ? (width, height) : (1920, 1080);
            var picture = LastPicture(clip, w, h);
            double scale = Math.Min((double)w / width, (double)h / height);
            double left = (w - width * scale) / 2, top = (h - height * scale) / 2;
            for (int i = 0; i < Fields.Length; i++)
            {
                var expected = Bt709(Fields[i]);
                var actual = Mean(picture, w, h, (int)(left + (i + 0.5) * width * scale / Fields.Length), h / 2);
                _out.WriteLine($"{codec} {resolution} {width}x{height} {Fields[i]}: expected {expected.Y:0} {expected.U:0} {expected.V:0}, got {actual}");
                Assert.InRange(actual.Y, expected.Y - 2.5, expected.Y + 2.5);
                Assert.InRange(actual.U, expected.U - 2.5, expected.U + 2.5);
                Assert.InRange(actual.V, expected.V - 2.5, expected.V + 2.5);
            }
            foreach (var (x, y) in Bars(w, h, left, top))
                Assert.Equal((16.0, 128.0, 128.0), Mean(picture, w, h, x, y));
        }
    }

    private static IEnumerable<(int X, int Y)> Bars(int w, int h, double left, double top)
    {
        if (left > 40) { yield return ((int)left / 2, h / 2); yield return (w - (int)left / 2, h / 2); }
        if (top > 40) { yield return (w / 2, (int)top / 2); yield return (w / 2, h - (int)top / 2); }
    }

    private async Task<bool> Works(string codec)
        => await new FFmpegService(_ffmpeg).HasEncoderAsync(codec)
           && FfRun.Run(_ffmpeg!, $"-hide_banner -loglevel error -f lavfi -i color=s=640x360:r=30:d=0.2 -c:v {codec} -f null -").ExitCode == 0;

    private string Record(string codec, ResolutionPreset resolution, bool ddagrab, int width, int height)
    {
        const int pictures = 10;
        var raw = new byte[width * height * 4];
        for (int y = 0, at = 0; y < height; y++)
            for (int x = 0; x < width; x++, at += 4)
            {
                var c = Fields[x * Fields.Length / width];
                (raw[at], raw[at + 1], raw[at + 2], raw[at + 3]) = ((byte)c.B, (byte)c.G, (byte)c.R, 255);
            }
        var source = Path.Combine(_dir, "screen.bgra");
        using (var file = File.Create(source))
            for (int i = 0; i < pictures; i++) file.Write(raw);

        string input = $"-f rawvideo -pixel_format bgra -video_size {width}x{height} -framerate 60 -i \"{source}\"";
        var clip = Path.Combine(_dir, $"{codec}_{resolution}_{ddagrab}_{width}.mp4");
        var args = FFmpegCommandBuilder.Build(Settings(codec, resolution), clip, segmentOutput: false,
            source: TestSources.Output(0, width: width, height: height), videoInputArgs: ddagrab ? null : input);
        if (ddagrab)
        {
            // No screen in a test: the same pictures, labelled the way ddagrab labels its own (vsrc_ddagrab.c).
            const string capture = "-f lavfi -i \"ddagrab=output_idx=0:framerate=60\"", download = "hwdownload,format=bgra";
            Assert.Contains(capture, args);
            Assert.Contains(download, args);
            args = args.Replace(capture, input)
                .Replace(download, "setparams=range=pc:colorspace=gbr:color_primaries=bt709:color_trc=iec61966-2-1,format=bgra");
        }
        var (code, err) = FfRun.Run(_ffmpeg!, args);
        // The one thing ffmpeg may say: it has to guess how long a raw file is (the real pictures come through a pipe).
        var complaints = err.Split('\n').Where(l => !string.IsNullOrWhiteSpace(l) && !l.Contains("Estimating duration")).ToList();
        Assert.True(code == 0 && complaints.Count == 0, $"exit {code}: {string.Join(" | ", complaints)}\n{args}");
        return clip;
    }

    /// <summary>The planes as they are in the file: nothing converts them on the way.</summary>
    private byte[] LastPicture(string clip, int w, int h)
    {
        var raw = clip + ".yuv";
        var (code, err) = FfRun.Run(_ffmpeg!, $"-hide_banner -loglevel error -i \"{clip}\" -f rawvideo -y \"{raw}\"");
        Assert.True(code == 0, err);
        int size = w * h * 3 / 2;
        using var file = File.OpenRead(raw);
        Assert.True(file.Length >= size && file.Length % size == 0, $"{file.Length} bytes are no {w}x{h} pictures");
        file.Seek(-size, SeekOrigin.End);
        var picture = new byte[size];
        file.ReadExactly(picture);
        return picture;
    }

    /// <summary>Mean of the 16x16 pixels around a point.</summary>
    private static (double Y, double U, double V) Mean(byte[] picture, int w, int h, int x, int y)
    {
        double Plane(int offset, int stride, int cx, int cy, int half)
        {
            long sum = 0;
            for (int dy = -half; dy < half; dy++)
                for (int dx = -half; dx < half; dx++) sum += picture[offset + (cy + dy) * stride + cx + dx];
            return sum / (4.0 * half * half);
        }
        return (Plane(0, w, x, y, 8), Plane(w * h, w / 2, x / 2, y / 2, 4), Plane(w * h * 5 / 4, w / 2, x / 2, y / 2, 4));
    }
}
