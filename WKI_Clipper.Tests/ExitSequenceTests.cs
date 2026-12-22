using System;
using System.Collections.Generic;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

/// <summary>
/// "Reset all settings" restarts the app. The new process gives up at once while the old one holds the single
/// instance mutex, and a save during teardown would bring the deleted settings back - so the order matters.
/// </summary>
public sealed class ExitSequenceTests
{
    private readonly List<string> _steps = new();
    private readonly List<string> _log = new();

    private void Run(bool restart, Action? teardown = null, Action? reset = null, Action? start = null)
        => ExitSequence.Run(
            teardown ?? (() => _steps.Add("teardown")),
            restart ? reset ?? (() => _steps.Add("delete")) : null,
            () => _steps.Add("release"),
            restart ? start ?? (() => _steps.Add("start")) : null,
            _log.Add);

    [Fact]
    public void A_restart_deletes_after_teardown_and_starts_after_the_release()
    {
        Run(restart: true);

        Assert.Equal(new[] { "teardown", "delete", "release", "start" }, _steps);
        Assert.Empty(_log);
    }

    [Fact]
    public void A_normal_exit_only_tears_down_and_releases()
    {
        Run(restart: false);

        Assert.Equal(new[] { "teardown", "release" }, _steps);
    }

    [Fact]
    public void A_failing_teardown_or_delete_still_releases_and_restarts()
    {
        Run(restart: true, teardown: () => throw new InvalidOperationException("busy"),
            reset: () => throw new InvalidOperationException("locked"));

        Assert.Equal(new[] { "release", "start" }, _steps);
        Assert.Equal(2, _log.Count);
    }

    [Fact]
    public void A_failed_restart_is_logged()
    {
        Run(restart: true, start: () => throw new InvalidOperationException("no exe"));

        Assert.Contains("no exe", Assert.Single(_log));
    }
}
