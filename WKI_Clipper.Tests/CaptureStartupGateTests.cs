using System.Threading.Tasks;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

public sealed class CaptureStartupGateTests
{
    [Fact]
    public async Task Capture_waits_for_encoder_selection()
    {
        var ready = new TaskCompletionSource();
        var gate = new CaptureStartupGate();
        int starts = 0;
        var run = gate.StartWhenReadyAsync(ready.Task, () => true, () => starts++);
        Assert.Equal(0, starts);
        ready.SetResult();
        await run;
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task A_pause_while_probing_prevents_the_later_automatic_start()
    {
        var ready = new TaskCompletionSource();
        var gate = new CaptureStartupGate();
        int starts = 0;
        var run = gate.StartWhenReadyAsync(ready.Task, () => true, () => starts++);
        Assert.True(gate.CancelPending());
        ready.SetResult();
        await run;
        Assert.Equal(0, starts);
    }

    [Fact]
    public async Task The_desired_state_is_checked_after_probing_not_before()
    {
        var ready = new TaskCompletionSource();
        var gate = new CaptureStartupGate();
        int starts = 0;
        bool enabled = true;
        var run = gate.StartWhenReadyAsync(ready.Task, () => enabled, () => starts++);
        enabled = false;
        ready.SetResult();
        await run;
        Assert.Equal(0, starts);
        Assert.False(gate.IsPending);
    }
}
