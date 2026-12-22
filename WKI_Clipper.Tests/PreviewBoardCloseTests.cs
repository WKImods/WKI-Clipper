using WKI_Clipper.Views;
using Xunit;

namespace WKI_Clipper.Tests;

public sealed class PreviewBoardCloseTests
{
    [Theory]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]    // pinned but switched off: the gallery goes with the board
    [InlineData(true, true, false)]    // the pinned gallery stays over the game, and so does its preview
    public void Previews_close_with_the_board_unless_the_gallery_stays(bool pinned, bool visible, bool closes)
        => Assert.Equal(closes, MediaPreviewWindow.ClosesWithBoard(pinned, visible));
}
