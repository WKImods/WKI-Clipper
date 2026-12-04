using System;
using System.Collections.Generic;

namespace WKI_Clipper.Services;

internal sealed class CaptureRecoveryBudget
{
    private readonly Queue<DateTime> _attempts = new();

    public bool TryTake(DateTime now)
    {
        lock (_attempts)
        {
            while (_attempts.TryPeek(out var previous) && now - previous >= TimeSpan.FromMinutes(1))
                _attempts.Dequeue();
            if (_attempts.Count >= 3) return false;
            _attempts.Enqueue(now);
            return true;
        }
    }
}
