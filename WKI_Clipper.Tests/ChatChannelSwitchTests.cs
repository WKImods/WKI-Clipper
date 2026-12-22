using WKI_Clipper.Views;
using Xunit;

namespace WKI_Clipper.Tests;

public sealed class ChatChannelSwitchTests
{
    [Theory]
    [InlineData(true, "alpha", "bravo", true)]
    [InlineData(true, "alpha", "ALPHA", false)]   // Twitch names are case-insensitive
    [InlineData(false, "alpha", "bravo", false)]  // disconnected: nothing goes on the network
    [InlineData(true, "alpha", "", false)]
    public void A_switch_is_pending_only_while_the_chat_runs_on_another_channel(bool enabled, string running, string saved, bool expected)
        => Assert.Equal(expected, ChatChannelSwitch.IsPending(enabled, running, saved));

    [Theory]
    [InlineData("", "bravo", true)]
    [InlineData("alpha", "bravo", true)]
    [InlineData("alpha", "Alpha", false)]
    [InlineData("alpha", "#Alpha", false)]       // an old settings.json may still hold the hash
    public void Lines_of_another_channel_are_not_kept(string running, string saved, bool expected)
        => Assert.Equal(expected, ChatChannelSwitch.IsOtherChannel(running, saved));
}
