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
}
