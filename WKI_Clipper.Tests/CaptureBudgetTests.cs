using System;
using System.IO;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

public class CaptureBudgetTests
{
    [Fact]
    public void AccountsForSegmentsAndSaveWorkspace()
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "seg_1_01.mp4"), new byte[10]);
            File.WriteAllBytes(Path.Combine(dir, "seg_2_01.mp4"), new byte[20]);
            File.WriteAllBytes(Path.Combine(dir, "_gif_src.mp4"), new byte[7]);
            File.WriteAllBytes(Path.Combine(dir, "holiday.mp4"), new byte[11]);
            Assert.True(DiskProbe.TryCacheBytes(dir, out var bytes));
            Assert.Equal(37, bytes);
        }
        finally { Directory.Delete(dir, true); }
        Assert.False(DiskProbe.TryCacheBytes(dir, out _));
    }

    [Theory]
    [InlineData(500, 50, 200, 100, 150)]
    [InlineData(180, 50, 200, 100, 80)]
    [InlineData(90, 10, 200, 100, 0)]
    [InlineData(900, 210, 200, 100, 0)]
    public void HonorsBothLimits(long free, long used, int maximum, int reserve, long remaining)
        => Assert.Equal(remaining << 20, DiskPlan.WriteAllowance(free << 20, used << 20, maximum, reserve));

    [Theory]
    [InlineData(true, 180, 190, 100, 25, 55)]
    [InlineData(true, 180, 160, 100, 25, 35)]
    [InlineData(false, 180, 90, 100, 25, 90)]
    [InlineData(true, 110, 110, 100, 25, 0)]
    public void SaveOnBufferVolumeKeepsReserveAndWriterHeadroom(bool sameVolume, long cacheFree,
        long outputFree, int reserve, long writerHeadroom, long expected)
        => Assert.Equal(expected << 20, DiskPlan.OutputWriteAllowance(sameVolume,
            cacheFree << 20, outputFree << 20, reserve, writerHeadroom << 20));

    [Fact]
    public void OnlyThreeRecoveriesPerFailureWindow()
    {
        var budget = new CaptureRecoveryBudget();
        var start = DateTime.UtcNow;
        Assert.True(budget.TryTake(start));
        Assert.True(budget.TryTake(start));
        Assert.True(budget.TryTake(start));
        Assert.False(budget.TryTake(start));
        Assert.True(budget.TryTake(start.AddMinutes(2)));
    }
}
