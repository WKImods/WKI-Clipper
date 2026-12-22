using WKI_Clipper.Views;
using Xunit;

namespace WKI_Clipper.Tests;

public sealed class GalleryRefreshTests
{
    [Theory]
    [InlineData(true, GalleryRefreshAction.Load)]
    [InlineData(false, GalleryRefreshAction.Remember)]   // hidden: no scan while a game is running
    public void A_changed_file_loads_at_once_only_in_a_visible_gallery(bool visible, GalleryRefreshAction expected)
        => Assert.Equal(expected, GalleryRefresh.OnFilesChanged(visible));

    [Theory]
    [InlineData(true, 0.1, GalleryRefreshAction.Load)]      // something was saved while hidden
    [InlineData(false, 0.1, GalleryRefreshAction.None)]     // just scanned (first load, a screenshot hiding the board)
    [InlineData(false, 60.0, GalleryRefreshAction.Load)]    // files may have changed outside the app
    [InlineData(false, null, GalleryRefreshAction.Load)]
    public void Becoming_visible_scans_when_stale_or_old(bool stale, double? secondsSinceScan, GalleryRefreshAction expected)
        => Assert.Equal(expected, GalleryRefresh.OnShown(stale,
            secondsSinceScan is double seconds ? TimeSpan.FromSeconds(seconds) : null));

    [Theory]
    [InlineData(3, 200, false, 3)]   // an automatic reload keeps the page
    [InlineData(3, 73, false, 3)]
    [InlineData(3, 72, false, 2)]    // the last entry of the page was deleted
    [InlineData(3, 0, false, 0)]
    [InlineData(3, 200, true, 0)]    // another filter, search or sort starts at the top
    public void Page_after_a_reload(int page, int matches, bool reset, int expected)
        => Assert.Equal(expected, GalleryRefresh.PageAfterReload(page, matches, 24, reset));
}
