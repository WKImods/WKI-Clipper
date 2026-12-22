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

    // ---- Ctrl+F9 while the encoders are still probed: the recording first, then the buffer that was about to start ----

    [Fact]
    public async Task A_recording_while_probing_only_puts_the_buffer_start_off()
    {
        var ready = new TaskCompletionSource();
        var gate = new CaptureStartupGate();
        int starts = 0;
        bool recording = false;
        var run = gate.StartWhenReadyAsync(ready.Task, () => !recording, () => starts++);

        gate.PostponePending();
        Assert.False(gate.IsPending);
        recording = true;
        ready.SetResult();
        await run;
        Assert.Equal(0, starts);

        recording = false;   // the recording ended (or could not start)
        Assert.True(gate.StartPostponed());
        Assert.Equal(1, starts);
        Assert.False(gate.StartPostponed());   // once
    }

    [Fact]
    public async Task Pressing_it_twice_keeps_the_buffer_start()
    {
        var ready = new TaskCompletionSource();
        var gate = new CaptureStartupGate();
        int starts = 0;
        var run = gate.StartWhenReadyAsync(ready.Task, () => true, () => starts++);
        gate.PostponePending();
        gate.PostponePending();   // the second Ctrl+F9 ends the recording the first one asked for
        ready.SetResult();
        await run;
        Assert.True(gate.StartPostponed());
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task Nothing_is_made_up_for_that_was_not_put_off()
    {
        var gate = new CaptureStartupGate();
        int starts = 0;
        gate.PostponePending();
        Assert.False(gate.StartPostponed());                                          // no start was waiting

        var ready = new TaskCompletionSource();
        var run = gate.StartWhenReadyAsync(ready.Task, () => true, () => starts++);
        gate.PostponePending();
        gate.ForgetPostponed();                                                       // the buffer was switched off meanwhile
        Assert.False(gate.StartPostponed());

        bool enabled = true;
        run = gate.StartWhenReadyAsync(ready.Task, () => enabled, () => starts++);
        gate.PostponePending();
        enabled = false;                                                              // or is no longer wanted
        Assert.False(gate.StartPostponed());
        enabled = true;
        Assert.False(gate.StartPostponed());
        ready.SetResult();
        await run;
        Assert.Equal(0, starts);

        run = gate.StartWhenReadyAsync(new TaskCompletionSource().Task, () => true, () => starts++);
        gate.PostponePending();
        await gate.StartWhenReadyAsync(Task.CompletedTask, () => true, () => starts++);   // it started in between
        Assert.Equal(1, starts);
        Assert.False(gate.StartPostponed());
    }
}
