using System;

namespace WKI_Clipper.Views;

public enum GalleryRefreshAction { None, Remember, Load }

/// <summary>
/// When the gallery reads the disk again. A widget window is only hidden when the board closes, so "loaded" happens
/// once per run; and a hidden gallery must not scan folders while a game is running.
/// </summary>
internal static class GalleryRefresh
{
    /// <summary>A scan younger than this is still good when the gallery reappears (first load, screenshot hiding the board).</summary>
    private static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(3);

    /// <summary>The app saved, cut, compressed or deleted a file.</summary>
    internal static GalleryRefreshAction OnFilesChanged(bool visible)
        => visible ? GalleryRefreshAction.Load : GalleryRefreshAction.Remember;

    /// <summary>The gallery became visible. Files can also come and go outside the app, hence the age check.</summary>
    internal static GalleryRefreshAction OnShown(bool stale, TimeSpan? sinceLastScan)
        => stale || sinceLastScan is not TimeSpan age || age > FreshFor ? GalleryRefreshAction.Load : GalleryRefreshAction.None;

    /// <summary>An automatic reload stays on the page (as far as it still exists); a new filter starts on the first one.</summary>
    internal static int PageAfterReload(int page, int matches, int pageSize, bool reset)
        => reset || matches <= 0 ? 0 : Math.Clamp(page, 0, (matches - 1) / pageSize);
}
