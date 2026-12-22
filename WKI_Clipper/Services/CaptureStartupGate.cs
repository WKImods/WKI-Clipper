using System;
using System.Threading.Tasks;

namespace WKI_Clipper.Services;

internal sealed class CaptureStartupGate
{
    private readonly object _gate = new();
    private long _generation;
    private (Func<bool> Desired, Action Start)? _pending, _postponed;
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

    /// <summary>
    /// Like <see cref="CancelPending"/>, but the start is only put off: a recording goes first (one capture at a time) and
    /// <see cref="StartPostponed"/> makes up for it afterwards.
    /// </summary>
    public void PostponePending()
    {
        lock (_gate)
            if (CancelPending()) _postponed = _pending;
    }

    /// <summary>Runs the start a recording put off, if it is still wanted. False = there was none.</summary>
    public bool StartPostponed()
    {
        lock (_gate)
        {
            if (_postponed is not { } start) return false;
            _postponed = null;
            if (!start.Desired()) return false;
            start.Start();
            return true;
        }
    }

    /// <summary>The user switched the buffer off: nothing starts after the recording.</summary>
    public void ForgetPostponed() { lock (_gate) _postponed = null; }

    public async Task StartWhenReadyAsync(Task preparation, Func<bool> desired, Action start)
    {
        long generation;
        lock (_gate) { generation = ++_generation; IsPending = true; _pending = (desired, start); }
        try
        {
            await preparation;
            lock (_gate)
                if (_generation == generation && desired())
                {
                    _postponed = null;
                    start();
                }
        }
        finally
        {
            lock (_gate) if (_generation == generation) IsPending = false;
        }
    }
}
