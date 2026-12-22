using System;

namespace WKI_Clipper.Services;

/// <summary>The order of the app's exit, including the restart after "reset all settings".</summary>
internal static class ExitSequence
{
    /// <param name="reset">Deletes the settings files: after <paramref name="teardown"/>, so nothing saves them again.</param>
    /// <param name="restart">Starts the new process: after <paramref name="release"/>, it does not wait for the mutex.</param>
    internal static void Run(Action teardown, Action? reset, Action release, Action? restart, Action<string> log)
    {
        Step(teardown, "Teardown");
        Step(reset, "Resetting the settings");
        Step(release, "Releasing the single-instance lock");
        Step(restart, "Restarting after the settings reset");

        void Step(Action? action, string what)
        {
            try { action?.Invoke(); }
            catch (Exception ex) { log($"{what} failed: {ex.Message}"); }
        }
    }
}
