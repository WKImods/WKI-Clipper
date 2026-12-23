using System;
using System.IO;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

/// <summary>
/// A screenshot takes a few hundred milliseconds and nothing holds back the next press, so two of the same second can
/// overlap. The first file does not exist yet when the second one picks its name.
/// </summary>
public sealed class ScreenshotNameTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("wki-shot-").FullName;
    private readonly ScreenshotService _shots = new(null!);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Shot(string suffix = "") => Path.Combine(_dir, $"Shot_Display_2026-12-23_19-42-33{suffix}.png");

    [Fact]
    public void Two_screenshots_that_overlap_get_two_names()
    {
        Assert.Equal(Shot(), _shots.ReservePath(Shot()));
        Assert.Equal(Shot(" (2)"), _shots.ReservePath(Shot()));
        Assert.Equal(Shot(" (3)"), _shots.ReservePath(Shot()));
    }

    [Fact]
    public void A_finished_screenshot_keeps_its_name_and_a_failed_one_gives_it_back()
    {
        var finished = _shots.ReservePath(Shot());
        File.WriteAllText(finished, "png");
        _shots.ReleasePath(finished);
        var failed = _shots.ReservePath(Shot());
        Assert.Equal(Shot(" (2)"), failed);

        _shots.ReleasePath(failed);
        Assert.Equal(Shot(" (2)"), _shots.ReservePath(Shot()));
    }
}
