using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

public sealed class ReconnectPolicyTests
{
    private static double Seconds(ReconnectBackoff backoff, double connectedFor)
        => backoff.Next(TimeSpan.FromSeconds(connectedFor)).TotalSeconds;

    [Fact]
    public void The_distance_grows_while_connections_die_young_up_to_a_minute()
    {
        var backoff = new ReconnectBackoff();

        Assert.Equal(new double[] { 2, 4, 8, 16, 32, 60, 60 },
            new[] { 0.0, 1, 30, 59, 0, 0, 0 }.Select(connected => Seconds(backoff, connected)));
    }

    [Fact]
    public void A_connection_that_held_for_a_minute_starts_over()
    {
        var backoff = new ReconnectBackoff();
        Seconds(backoff, 0);
        Seconds(backoff, 0);

        Assert.Equal(2, Seconds(backoff, 60));
        Assert.Equal(4, Seconds(backoff, 0));
    }

    [Fact]
    public async Task A_connect_that_hangs_ends_as_a_failure()
        => await Assert.ThrowsAsync<TimeoutException>(() => ReconnectBackoff.ConnectAsync(
            token => Task.Delay(Timeout.Infinite, token), TimeSpan.FromMilliseconds(50), CancellationToken.None));

    [Fact]
    public async Task Disconnecting_during_a_connect_stays_a_cancellation()
    {
        using var cts = new CancellationTokenSource();
        var connect = ReconnectBackoff.ConnectAsync(
            token => Task.Delay(Timeout.Infinite, token), TimeSpan.FromMinutes(1), cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect);
    }
}
