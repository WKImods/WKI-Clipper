using System;
using System.Threading;
using System.Threading.Tasks;

namespace WKI_Clipper.Services;

/// <summary>How long to wait before the next connection attempt, and how long one attempt may take.</summary>
internal sealed class ReconnectBackoff
{
    /// <summary>Only a connection that held this long counts as healthy; being accepted and dropped at once does not.</summary>
    private static readonly TimeSpan Stable = TimeSpan.FromSeconds(60);
    private const int FirstSeconds = 2, MaxSeconds = 60;
    private int _seconds = FirstSeconds;

    internal TimeSpan Next(TimeSpan connectedFor)
    {
        if (connectedFor >= Stable) _seconds = FirstSeconds;
        var delay = TimeSpan.FromSeconds(_seconds);
        _seconds = Math.Min(_seconds * 2, MaxSeconds);
        return delay;
    }

    /// <summary>A hanging connect must end as a failure, or there is never another attempt.</summary>
    internal static async Task ConnectAsync(Func<CancellationToken, Task> connect, TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try { await connect(limit.Token).ConfigureAwait(false); }
        catch (Exception ex) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"no connection within {timeout.TotalSeconds:0} s", ex);
        }
    }
}
