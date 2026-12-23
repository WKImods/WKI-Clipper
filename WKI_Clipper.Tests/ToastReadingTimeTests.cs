using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

public sealed class ToastReadingTimeTests
{
    [Theory]
    [InlineData(20, 3.5)]     // short: the usual time
    [InlineData(126, 7.0)]
    [InlineData(2000, 12.0)]  // never in the way for longer
    public void A_long_message_stays_long_enough_to_be_read(int length, double expected)
        => Assert.Equal(expected, ToastService.ReadingSeconds(new string('x', length), atLeast: 3.5), 3);
}
