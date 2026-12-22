using NAudio.Wave;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

public class CaptureDownmixTests
{
    [Theory]
    [InlineData(6, 2, true, true)]
    [InlineData(6, 4, true, false)]
    [InlineData(8, 7, false, true)]
    [InlineData(1, 0, true, true)]
    [InlineData(2, 1, false, true)]
    public void RoutesSpeakerToStereo(int channels, int speaker, bool left, bool right)
    {
        var input = new BufferedWaveProvider(WaveFormat.CreateIeeeFloatWaveFormat(48000, channels));
        var frame = new byte[4 * channels];
        System.BitConverter.GetBytes(0.8f).CopyTo(frame, speaker * 4);
        input.AddSamples(frame, 0, frame.Length);
        var converted = AudioPipeService.ToTargetFormat(input);
        var output = new float[2];
        Assert.Equal(2, converted.Read(output, 0, 2));
        Assert.Equal(left, output[0] > 0);
        Assert.Equal(right, output[1] > 0);
    }

    /// <summary>Games and music mostly play on the front pair: it must be as loud in the clip as on a stereo device.</summary>
    [Theory]
    [InlineData(2, 0, 1f, 0f)]
    [InlineData(6, 0, 1f, 0f)]
    [InlineData(6, 1, 0f, 1f)]
    [InlineData(6, 2, .707f, .707f)]   // center
    [InlineData(6, 3, .25f, .25f)]     // LFE
    [InlineData(6, 4, .707f, 0f)]
    [InlineData(8, 0, 1f, 0f)]
    [InlineData(8, 2, .707f, .707f)]
    [InlineData(8, 5, 0f, .707f)]
    [InlineData(8, 7, 0f, .707f)]
    public void EverySpeakerKeepsItsLevel(int channels, int speaker, float left, float right)
    {
        var output = Mix(channels, c => c == speaker ? 0.5f : 0f);
        Assert.Equal(0.5f * left, output[0], precision: 3);
        Assert.Equal(0.5f * right, output[1], precision: 3);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(8)]
    public void EverythingAtFullScaleStaysWithinTheLimits(int channels)
    {
        Assert.Equal(new[] { 1f, 1f }, Mix(channels, _ => 1f));
        Assert.Equal(new[] { -1f, -1f }, Mix(channels, _ => -1f));
    }

    private static float[] Mix(int channels, System.Func<int, float> speaker)
    {
        var input = new BufferedWaveProvider(WaveFormat.CreateIeeeFloatWaveFormat(48000, channels));
        for (int c = 0; c < channels; c++) input.AddSamples(System.BitConverter.GetBytes(speaker(c)), 0, 4);
        var output = new float[2];
        Assert.Equal(2, AudioPipeService.ToTargetFormat(input).Read(output, 0, 2));
        return output;
    }
}
