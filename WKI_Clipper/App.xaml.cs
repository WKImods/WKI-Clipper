using System;
using System.Threading;
using System.Windows;
using WKI_Clipper.Models;
using WKI_Clipper.Services;
using WKI_Clipper.ViewModels;
using WKI_Clipper.Views;

namespace WKI_Clipper;

public partial class App : Application
{
    private const string SingleInstanceMutexName = "WKI_Clipper.SingleInstance.5F3A2B1C";

    private Mutex? _singleInstanceMutex;
    public static AppHost Host { get; private set; } = null!;
    private WidgetHost? _widgetHost;
    private bool _clickerHostMode;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Release mode of the native AutoClicker (after a helper was killed): let go of its keys and leave, before anything else.
        if (Services.AutoClicker.ClickerRelease.IsInvocation(e.Args))
        {
            _clickerHostMode = true;
            Shutdown(ClickerHost.HostMain.RunRelease(e.Args));
            return;
        }

        // Helper-process mode of the native AutoClicker: none of the app below runs - no mutex, settings, logger file, tray or window.
        if (ClickerHost.HostMain.IsHostInvocation(e.Args))
        {
            _clickerHostMode = true;
            RunClickerHost(e.Args);
            return;
        }

        DispatcherUnhandledException += (s, ex) =>
        {
            Logger.Error("Dispatcher unhandled exception", ex.Exception);
            MessageBox.Show(L.T("Unerwarteter Fehler: ", "Unhandled error: ") + ex.Exception.Message
                + "\n\nLog: " + Logger.Path, "WKI Clipper", MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (s, ex) =>
        {
            Logger.Error("AppDomain unhandled exception", (ex.ExceptionObject as Exception)
                ?? new Exception(ex.ExceptionObject?.ToString() ?? "unknown"));
            // The process dies and the job kills the helper without a release: end it now and let go of what it may hold.
            try { Host?.Clicker.Abort(); } catch { }
        };

        Logger.Rotate();
        Logger.Info("==================== WKI Clipper start ====================");

        // Single-instance lock
        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            Logger.Warn("Another instance is already running. Exiting.");
            // Runs before settings/L are initialized → show both languages.
            MessageBox.Show("WKI Clipper läuft bereits (siehe Tray).\nWKI Clipper is already running (see tray).", "WKI Clipper",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        try
        {
            Host = new AppHost();
            Logger.Info("AppHost constructed.");

            // The saved colour theme goes on before the first window exists, so nothing ever shows in the wrong colours.
            // The default needs no swap: Theme.xaml IS the default theme.
            if (!ThemePaletteBuilder.IsDefault(Host.Settings.Current.Theme))
            {
                try { Host.Theme.Apply(ThemePaletteBuilder.Build(Host.Settings.Current.Theme)); }
                catch (Exception ex) { Logger.Warn("Colour theme could not be applied - starting with the default: " + ex.Message); }
            }

            Host.Initialize();
            Logger.Info("AppHost initialized.");

            Host.Hotkeys.HotkeyPressed += OnHotkeyPressed;
            // Controller combos go through the SAME switch as the keyboard hotkeys, so F9 behaviour, sounds and
            // refusals are identical. The service raises on its poll thread; the action runs on the UI thread.
            Host.Gamepad.ActionTriggered += action => Dispatcher.BeginInvoke(new Action(() => OnHotkeyPressed(Host.Gamepad, action)));
            Host.Gamepad.ApplySettings();
            Host.Hotkeys.HotkeyRegistrationFailed += (_, conflicts) =>
                ToastService.Show(Views.ToastKind.Warning, L.T("Hotkey-Konflikt", "Hotkey conflict"),
                    HotkeyConflicts.Describe(Host.Settings.Current, conflicts), durationSeconds: 6.0 + conflicts.Count);

            // Tray state + toast notifications
            Host.ReplayBuffer.BufferStateChanged += (_, running) =>
            {
                if (Host.ManualRecording.IsRecording) return;
                TrayHost.UpdateState(running ? TrayState.BufferActive : TrayState.Idle,
                    running ? DurationText.Format(Host.ReplayBuffer.EffectiveDurationSeconds) : null);
            };
            // "clip-save" is one toast over a clip's whole life: progress while a long clip is written, then
            // the result in the same spot (a short clip shows only the result).
            const string ClipToastKey = "clip-save";
            long lastProgress = -1;
            Host.ReplayBuffer.SaveStarted += (_, kind) =>
            {
                if (kind == SaveKind.Clip) Interlocked.Exchange(ref lastProgress, -1);
            };
            Host.ReplayBuffer.SaveProgress += (_, p) =>
            {
                if (p.Kind != SaveKind.Clip) return;
                // Short clips are done before a progress toast would be worth the flicker.
                if (p.ClipSeconds < DurationText.LongClipSeconds && p.Elapsed < TimeSpan.FromSeconds(3)) return;
                int pct = (int)Math.Floor(p.Fraction * 100);
                long step = pct * 2L + (p.Phase == SavePhase.Finalizing ? 1 : 0);   // a phase change counts as an update, too
                if (Interlocked.Exchange(ref lastProgress, step) == step) return;
                string len = DurationText.Format(p.ClipSeconds);
                ToastService.ShowOrUpdate(ClipToastKey, Views.ToastKind.Clip,
                    L.T($"Speichere {len}-Clip … {pct} %", $"Saving {len} clip … {pct} %"),
                    p.Phase == SavePhase.Finalizing
                        ? L.T("Finalisiere …", "Finalizing …")
                        : SaveKeyHints.BlockedUntilFinished(Host.Settings.Current),   // the user's own keys, not the defaults
                    durationSeconds: 20);
            };
            Host.ReplayBuffer.ReplaySaved += (_, info) =>
            {
                bool gaps = info.Gaps.Count > 0;
                string body = System.IO.Path.GetFileName(info.Path);
                if (gaps)
                    body += "\n" + ClipStitcher.GapToastLine(info.Gaps);
                else if (info.Seconds < info.RequestedSeconds - 10)
                    body += "\n" + L.T(
                        $"Buffer hatte erst {DurationText.FormatActual(info.Seconds)} von {DurationText.Format(info.RequestedSeconds)}",
                        $"Buffer only had {DurationText.FormatActual(info.Seconds)} of {DurationText.Format(info.RequestedSeconds)}");
                ToastService.ShowOrUpdate(ClipToastKey, Views.ToastKind.Clip,
                    L.T($"Clip gespeichert ({DurationText.FormatActual(info.Seconds)})",
                        $"Clip saved ({DurationText.FormatActual(info.Seconds)})"),
                    body, info.Path, gaps ? 8.0 : 4.0);
            };
            Host.ReplayBuffer.GifSaved += (_, path) =>
            {
                ToastService.Show(Views.ToastKind.Clip,
                    L.T($"GIF gespeichert ({Host.Settings.Current.Gif.DurationSeconds} s)",
                        $"GIF saved ({Host.Settings.Current.Gif.DurationSeconds} s)"),
                    System.IO.Path.GetFileName(path),
                    path);
            };
            Host.ReplayBuffer.BufferError += (_, msg) =>
            {
                ToastService.Show(Views.ToastKind.Warning, L.T("Buffer-Fehler", "Buffer error"), msg,
                    durationSeconds: ToastService.ReadingSeconds(msg, atLeast: 6.0));
            };
            Host.ReplayBuffer.BufferInfo += (_, msg) =>
            {
                ToastService.Show(Views.ToastKind.Info, L.T("Replay-Buffer", "Replay buffer"), msg,
                    durationSeconds: ToastService.ReadingSeconds(msg, atLeast: 3.5));
            };
            // The recorded monitor is not the one it should be (fallback to the primary), or is again.
            Host.ReplayBuffer.CaptureNotice += (_, notice) =>
            {
                ToastService.Show(notice.IsWarning ? Views.ToastKind.Warning : Views.ToastKind.Info,
                    L.T("Aufnahme-Monitor", "Capture monitor"), notice.Message, durationSeconds: notice.IsWarning ? 6.0 : 3.5);
            };
            // Sound cues. A save plays its cue when it STARTS (a long clip takes a while to write, the
            // feedback belongs to the key press); only save refusals/failures map to the error cue.
            Host.ReplayBuffer.SaveStarted += (_, _) => Host.Sounds.Play(SoundCue.ClipSaved);
            Host.ReplayBuffer.SaveFailed += (_, failure) =>
            {
                Host.Sounds.Play(SoundCue.Error);
                // A failed long save must not leave "Speichere … 42 %" standing; the reason arrives as its own notice.
                // A second press that was only refused (busy) does not end the running save - its toast stays.
                if (ClipSavePolicy.ClosesProgressToast(failure)) ToastService.Close(ClipToastKey);
            };
            // A part after a mode switch opens its audio anew: said again only when something else is missing now.
            string? recordingAudioWarning = null;
            void ShowRecordingAudioWarning()
            {
                var warning = Host.ManualRecording.AudioWarning;
                if (warning is not null && warning != recordingAudioWarning)
                    ToastService.Show(Views.ToastKind.Warning, L.T("Audioquelle nicht verfügbar", "Audio source unavailable"),
                        warning, durationSeconds: 7);
                recordingAudioWarning = warning;
            }
            Host.ManualRecording.RecordingStarted += (_, path) =>
            {
                Host.Sounds.Play(SoundCue.RecordingStarted);
                TrayHost.UpdateState(TrayState.Recording, System.IO.Path.GetFileNameWithoutExtension(path));
                ToastService.Show(Views.ToastKind.Recording, L.T("Aufnahme gestartet", "Recording started"),
                    System.IO.Path.GetFileName(path), durationSeconds: 2.5);
                recordingAudioWarning = null;
                ShowRecordingAudioWarning();
                ShowRecIndicator();
            };
            Host.ManualRecording.RecordingStopped += (_, result) =>
            {
                HideRecIndicator();
                // Revert the tray icon regardless of outcome.
                TrayHost.UpdateState(Host.ReplayBuffer.IsRunning ? TrayState.BufferActive : TrayState.Idle,
                    Host.ReplayBuffer.IsRunning ? DurationText.Format(Host.ReplayBuffer.EffectiveDurationSeconds) : null);
                Host.Sounds.Play(result.Success ? SoundCue.RecordingStopped : SoundCue.Error);
                if (result.Success)
                    ToastService.Show(Views.ToastKind.Recording, L.T("Aufnahme gespeichert", "Recording saved"),
                        System.IO.Path.GetFileName(result.Path) + (result.Note is { } note ? "\n" + note : ""), result.Path,
                        durationSeconds: result.Note is null ? 4.0 : 8.0);
                else
                    ToastService.Show(Views.ToastKind.Warning, L.T("Aufnahme fehlgeschlagen", "Recording failed"),
                        result.Error ?? L.T("Unbekannter Fehler.", "Unknown error."), durationSeconds: 6.0);
            };
            // A mode switch ended a part of the Ctrl+F9 recording: that part is saved, the recording goes on in the next file.
            Host.ManualRecording.RecordingContinued += (_, part) =>
            {
                TrayHost.UpdateState(TrayState.Recording, System.IO.Path.GetFileNameWithoutExtension(part.NextPath));
                ToastService.Show(Views.ToastKind.Recording, L.T("Aufnahme läuft weiter", "Recording continues"),
                    part.Message + "\n" + L.T($"Gespeichert: {System.IO.Path.GetFileName(part.KeptPath)}",
                                              $"Saved: {System.IO.Path.GetFileName(part.KeptPath)}"),
                    part.KeptPath, durationSeconds: 5.0);
                ShowRecordingAudioWarning();
            };
            Host.Screenshots.ScreenshotSaved += (_, path) =>
            {
                Host.Sounds.Play(SoundCue.Screenshot);
                ToastService.Show(Views.ToastKind.Screenshot, "Screenshot",
                    System.IO.Path.GetFileName(path), path);
            };
            // Failed screenshots used to be silent.
            Host.Screenshots.ScreenshotFailed += (_, _) => Host.Sounds.Play(SoundCue.Error);

            if (Host.Settings.Current.ReplayBuffer.Enabled && Host.Settings.Current.Behavior.StartBufferOnLaunch)
            {
                Logger.Info("Starting replay buffer after encoder detection.");
                _ = Host.StartCaptureOnLaunchAsync();
            }

            _widgetHost = new WidgetHost(Host);
            _widgetHost.RestorePinned();
            // A shortcut start closes the board first - but a hotkey start with the board closed must not touch it (and never open it).
            Host.CloseBoard = () => { if (_widgetHost.IsBoardOpen) _widgetHost.CloseBoard(); };
            // Own screenshots hide the overlay first (widgets are otherwise capture-visible now).
            Host.Screenshots.OverlayHider = () => _widgetHost.HideDuringCapture();
            Logger.Info("WidgetHost constructed.");
            // Board is opened via hotkey / tray — pinned widgets already restored.

            TrayHost.Install(Host, _widgetHost);
            Host.Settings.PersistenceStatusChanged += (_, _) =>
            {
                if (Host.Settings.PersistenceError is not null)
                    ToastService.Show(Views.ToastKind.Warning,
                        L.T("Einstellungen nicht gespeichert", "Settings not saved"),
                        L.T("Änderungen gelten nur bis zum Beenden. Prüfe den AppData-Ordner und versuche erneut zu speichern.",
                            "Changes only last until exit. Check the AppData folder and try saving again."), durationSeconds: 8);
            };
            if (Host.Settings.IsFirstRun)
            {
                foreach (var state in Host.Settings.Current.Widgets.Widgets)
                    state.Visible = state.Id is WidgetId.Capture or WidgetId.Audio or WidgetId.Gallery;
                Host.Settings.Save();
                _widgetHost.OpenBoard();
            }

            // Move the first-open cost of the widget board to startup: without this the
            // first Ctrl+Alt+G built every window live, which looked like the overlay
            // opening "window by window". Delayed so the replay buffer's ffmpeg spin-up
            // gets the machine to itself first.
            if (Host.Settings.Current.Behavior.PrewarmWidgets)
            {
                _ = Dispatcher.InvokeAsync(async () =>
                {
                    await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(4));
                    try { await _widgetHost.PrewarmAsync(); }
                    catch (Exception ex) { Logger.Warn("Widget prewarm failed: " + ex.Message); }
                });
            }
            Logger.Info("TrayHost installed.");

            Logger.Info("Startup complete.");
        }
        catch (Exception ex)
        {
            Logger.Error("Startup failure", ex);
            MessageBox.Show(L.T("Startup-Fehler: ", "Startup error: ") + ex.Message + L.T("\n\nSiehe Log:\n", "\n\nSee the log:\n") + Logger.Path,
                "WKI Clipper", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
        }
    }

    /// <summary>
    /// The host runs on a pool thread (it blocks on its pipe); the application, which has no window, ends with the host's exit code
    /// once it is done. Everything the host needs is in <see cref="ClickerHost.HostMain"/>.
    /// </summary>
    private void RunClickerHost(string[] args)
    {
        System.Threading.Tasks.Task.Run(() => ClickerHost.HostMain.Run(args)).ContinueWith(t =>
        {
            int code = t.IsCompletedSuccessfully ? t.Result : ClickerHost.HostMain.ExitFailure;
            Dispatcher.BeginInvoke(new Action(() => Shutdown(code)));
        });
    }

    private async void OnHotkeyPressed(object? sender, string action)
    {
        Logger.Info($"Hotkey fired: {action}");
        try
        {
            // Stream-deck tile hotkeys: "StreamButton:{slot}" → run the tile's OBS action.
            if (action.StartsWith(HotkeyService.StreamButtonPrefix, StringComparison.Ordinal)
                && int.TryParse(action.AsSpan(HotkeyService.StreamButtonPrefix.Length), out int slot))
            {
                await Host.Obs.ExecuteSlotAsync(slot);
                return;
            }

            // Shortcut-bar hotkeys: "App:{entryId}" → start that program like the bar's click would.
            if (ShortcutHotkeys.TryParse(action, out var shortcutId))
            {
                Host.Shortcuts.Launch(shortcutId);
                return;
            }

            if (ClipActions.IsAction(action))
            {
                await Host.ReplayBuffer.SaveLastAsync(ClipActions.RequestedSeconds(Host.Settings.Current, action));
                return;
            }

            switch (action)
            {
                case HotkeyActions.SaveReplay:
                    await Host.ReplayBuffer.SaveLastAsync();
                    break;
                case HotkeyActions.Screenshot:
                    await Host.Screenshots.CaptureAsync();
                    break;
                case HotkeyActions.ToggleRecording:
                    await Host.ToggleRecordingAsync();
                    break;
                case HotkeyActions.ToggleOverlay:
                    ToggleOverlay();
                    break;
                case HotkeyActions.ToggleBuffer:
                    await Host.ToggleReplayBufferAsync();
                    break;
                case HotkeyActions.ToggleCrosshair:
                    ToggleCrosshair();
                    break;
                case HotkeyActions.SaveGif:
                    await Host.ReplayBuffer.SaveGifAsync();
                    break;
                case HotkeyActions.SpotifyPlayPause:
                    await Host.Spotify.TogglePlayPauseAsync();
                    break;
                case HotkeyActions.SpotifyNext:
                    await Host.Spotify.NextAsync();
                    break;
                case HotkeyActions.SpotifyPrevious:
                    await Host.Spotify.PreviousAsync();
                    break;
                case HotkeyActions.TogglePerfOverlay:
                    if (_widgetHost != null)
                    {
                        bool on = _widgetHost.TogglePerfOverlay();
                        ToastService.Show(Views.ToastKind.Info, L.T("Leistungs-Overlay", "Performance overlay"),
                            on ? L.T("Eingeblendet", "Shown") : L.T("Ausgeblendet", "Hidden"), durationSeconds: 1.6);
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            Logger.Error($"Hotkey action {action} threw", ex);
        }
    }

    private Views.RecordingIndicatorWindow? _recIndicator;

    private void ShowRecIndicator()
    {
        if (Host?.Settings.Current.Behavior.ShowRecordingIndicator != true) return;
        Dispatcher.Invoke(() =>
        {
            try
            {
                _recIndicator ??= new Views.RecordingIndicatorWindow();
                var screen = System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Cursor.Position);
                _recIndicator.StartOn(screen);
            }
            catch (Exception ex) { Logger.Warn("REC indicator show failed: " + ex.Message); }
        });
    }

    private void HideRecIndicator()
    {
        Dispatcher.Invoke(() => { try { _recIndicator?.StopIndicator(); } catch { } });
    }

    private void ToggleOverlay() => _widgetHost?.ToggleBoard();

    private void ToggleCrosshair()
    {
        if (_widgetHost is null) return;
        bool on = _widgetHost.ToggleCrosshair();

        // Tell the user why nothing appeared if the library is still empty.
        bool hasImage = Host.Crosshairs.GetById(Host.Settings.Current.Crosshair.ActiveId) != null;
        if (on && !hasImage)
        {
            ToastService.Show(Views.ToastKind.Warning, "Crosshair",
                L.T("Kein Bild gewählt — im Widget Gaming Utilities (Tab Fadenkreuz) ein PNG hinzufügen.",
                    "No image selected — add a PNG in the Gaming Utilities widget (Crosshair tab)."), durationSeconds: 5);
            return;
        }
        ToastService.Show(Views.ToastKind.Info, "Crosshair",
            on ? L.T("Eingeblendet", "Shown") : L.T("Ausgeblendet", "Hidden"), durationSeconds: 1.6);
    }

    /// <summary>
    /// Windows is shutting down or logging off. OnExit does NOT reliably run in that case,
    /// which left the capture pipeline (and its ffmpeg) to be killed mid-flight — exactly
    /// the unclean teardown suspected of leaving driver-level capture state behind.
    /// </summary>
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        if (_clickerHostMode) { base.OnSessionEnding(e); return; }   // the host process never touches the clipper's log
        Logger.Info($"Session ending ({e.ReasonSessionEnding}) — shutting the capture down cleanly.");
        // Widgets first: the web widgets flush their browser storage on dispose.
        try { _widgetHost?.Dispose(); } catch (Exception ex) { Logger.Warn("Widget dispose failed: " + ex.Message); }
        try { Host?.Dispose(); } catch (Exception ex) { Logger.Warn("Shutdown dispose failed: " + ex.Message); }
        base.OnSessionEnding(e);
    }

    private bool _resetAndRestart;

    /// <summary>"Reset all settings": shuts down, then deletes the settings and starts again from <see cref="OnExit"/>.</summary>
    internal void ResetSettingsAndRestart()
    {
        _resetAndRestart = true;
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_clickerHostMode) { base.OnExit(e); return; }
        Logger.Info("App exiting.");
        ExitSequence.Run(
            teardown: () =>
            {
                try { _widgetHost?.Dispose(); } catch { }
                try { Host?.Dispose(); } catch { }
            },
            // Includes settings.json.bak: Load() would otherwise restore the old settings from it.
            reset: _resetAndRestart ? () => Host.Settings.DeleteSettingsFiles() : null,
            release: () =>
            {
                try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
                _singleInstanceMutex?.Dispose();
            },
            restart: _resetAndRestart ? StartNewInstance : null,
            log: Logger.Error);
        base.OnExit(e);
    }

    private static void StartNewInstance()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("The path of the program is unknown.");
        using var started = System.Diagnostics.Process.Start(exe);
    }
}
