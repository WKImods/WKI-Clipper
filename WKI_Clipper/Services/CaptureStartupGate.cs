using System;
using System.Threading.Tasks;

namespace WKI_Clipper.Services;

internal sealed class CaptureStartupGate
{
    private readonly object _gate = new();
    private long _generation;
    public bool IsPending { get; private set; }

    public bool CancelPending()
    {
        lock (_gate)
        {
            bool pending = IsPending;
            ++_generation;
            IsPending = false;
            return pending;
        }
    }

    public async Task StartWhenReadyAsync(Task preparation, Func<bool> desired, Action start)
    {
        long generation;
        lock (_gate) { generation = ++_generation; IsPending = true; }
        try
        {
            await preparation;
            lock (_gate)
                if (_generation == generation && desired()) start();
        }
        finally
        {
            lock (_gate) if (_generation == generation) IsPending = false;
        }
    }
}
