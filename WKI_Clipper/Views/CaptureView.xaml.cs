using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using WKI_Clipper.Models;
using WKI_Clipper.Services;
// WinForms is also referenced (UseWindowsForms=true); Button/CheckBox/ComboBox are
// aliased globally (GlobalUsings), these are the remaining ambiguous WPF controls.
using RadioButton = System.Windows.Controls.RadioButton;
using Orientation = System.Windows.Controls.Orientation;
using UniformGrid = System.Windows.Controls.Primitives.UniformGrid;

namespace WKI_Clipper.Views;

/// <summary>
/// The primary tab: one place that shows AND controls what gets clipped — the
/// capture target (Auto / specific window / whole monitor), audio coupling, and
/// a live "what F9/Ctrl+F9 will capture" readout, plus the main action buttons.
/// </summary>
public partial class CaptureView : UserControl
{
    private static readonly Color Green = Color.FromRgb(0x4A, 0xD8, 0x6A);
    private static readonly Color Grey = Color.FromRgb(0x55, 0x55, 0x55);

    private DispatcherTimer? _timer;
    private TextBlock? _targetText;
    private TextBlock? _audioText;
    private TextBlock? _noteText;
    private TextBlock? _diagnosticsText;
    private readonly System.Collections.Generic.Dictionary<string, Button> _actionButtons = new();
    // Shown in the Automatik panel while the lookback is long: Alt-Tab leaves holes in a 5+ minute clip.
    private TextBlock? _autoLongWarn;
    private System.Windows.Shapes.Ellipse? _bufferDot;
    private TextBlock? _bufferText;
    private System.Windows.Shapes.Ellipse? _recDot;
    private TextBlock? _recText;

    private RadioButton? _autoRadio, _windowRadio, _monitorRadio;
    private StackPanel? _windowPanel, _monitorPanel, _autoPanel;
    private ComboBox? _windowBox, _monitorBox;
    // True while the monitor list is rebuilt: the SelectionChanged that causes is not a user pick.
    private bool _rebuildingMonitors;
    private TextBlock? _autoLiveText;
    private TextBlock? _autoHelp;

    public CaptureView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (RowsContainer.Children.Count == 0)
            BuildUi();
        else
            RefreshMonitorList();   // monitors may have changed while this view was not shown
        if (App.Host?.DisplayWatcher is { } watcher)
        {
            watcher.TopologyChanged -= OnTopologyChanged;
            watcher.TopologyChanged += OnTopologyChanged;
        }
        UpdatePickerVisibility();
        Refresh();
        _timer?.Stop();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _timer?.Stop();
        _timer = null;
        if (App.Host?.DisplayWatcher is { } watcher)
            watcher.TopologyChanged -= OnTopologyChanged;
    }

    /// <summary>A monitor came, went or changed its mode (raised on a pool thread): the list follows, the choice stays.</summary>
    private void OnTopologyChanged()
        => Dispatcher.BeginInvoke(new Action(() =>
        {
            RefreshMonitorList();
            Refresh();
        }));

    private void BuildUi()
    {
        var host = App.Host;
        if (host is null) return;

        HeadingText.Text = L.T("Aufnahme", "Capture");
        SubheadingText.Text = L.T(
            "Hier prüfst du Bild, Ton und verfügbaren Rückblick. Wähle dein Spiel oder einen Monitor; stelle im Audio-Widget Mikrofon und Tonspuren ein. Änderungen wirken sofort.",
            "Check video, audio and available lookback here. Choose your game or a monitor; set microphone and tracks in the Audio widget. Changes apply immediately.");

        // ---- Live "what gets captured" head ----
        _targetText = new TextBlock
        {
            Foreground = (Brush)FindResource("TextBrush"),
            FontSize = 17, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap
        };
        _audioText = new TextBlock { Style = (Style)FindResource("MutedStyle"), Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
        _noteText = new TextBlock { Foreground = (Brush)FindResource("AccentBrush"), Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        _bufferDot = MakeDot();
        _bufferText = MakeRowText();
        _recDot = MakeDot();
        _recText = MakeRowText();

        var headStack = new StackPanel();
        headStack.Children.Add(_targetText);
        headStack.Children.Add(_audioText);
        headStack.Children.Add(_noteText);
        _diagnosticsText = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), Style = (Style)FindResource("MutedStyle") };
        headStack.Children.Add(_diagnosticsText);
        headStack.Children.Add(new Border { Height = 1, Background = (Brush)FindResource("BorderBrush"), Margin = new Thickness(0, 12, 0, 12) });
        headStack.Children.Add(MakeIconRow(_bufferDot, _bufferText));
        headStack.Children.Add(MakeIconRow(_recDot, _recText));
        RowsContainer.Children.Add(MakeCard(
            L.T("Was wird aufgenommen?", "What gets captured?"),
            L.T("Aufnahmeziel und Bereitschaft für deine Clips.", "Capture target and readiness for your clips."),
            headStack));

        // ---- Target mode ----
        var modeStack = new StackPanel();
        _autoRadio = MakeRadio(L.T("Automatik (Fenster im Vordergrund)", "Automatic (foreground window)"));
        _windowRadio = MakeRadio(L.T("Bestimmtes Fenster", "Specific window"));
        _monitorRadio = MakeRadio(L.T("Ganzer Monitor", "Whole monitor"));
        var mode = host.Settings.Current.Capture.Mode;
        _autoRadio.IsChecked = mode == CaptureMode.Auto;
        _windowRadio.IsChecked = mode == CaptureMode.Window;
        _monitorRadio.IsChecked = mode == CaptureMode.Monitor;
        _autoRadio.Checked += (_, _) => SetMode(CaptureMode.Auto);
        _windowRadio.Checked += (_, _) => SetMode(CaptureMode.Window);
        _monitorRadio.Checked += (_, _) => SetMode(CaptureMode.Monitor);
        modeStack.Children.Add(_autoRadio);
        modeStack.Children.Add(_windowRadio);
        modeStack.Children.Add(_monitorRadio);

        // Auto panel: live "what would be captured right now" + explanatory note.
        _autoPanel = new StackPanel { Margin = new Thickness(24, 6, 0, 0) };
        _autoLiveText = new TextBlock
        {
            Foreground = (Brush)FindResource("TextBrush"),
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6),
            TextWrapping = TextWrapping.Wrap
        };
        _autoPanel.Children.Add(_autoLiveText);
        _autoHelp = new TextBlock { Style = (Style)FindResource("MutedStyle"), TextWrapping = TextWrapping.Wrap };
        _autoPanel.Children.Add(_autoHelp);
        _autoLongWarn = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(0xE0, 0xA8, 0x40)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = Visibility.Collapsed,
            Text = L.T("Langer Rückblick + Automatik: Alt-Tab erzeugt Lücken. Für Admin-Beweise „Ganzer Monitor“ oder „Bestimmtes Fenster“ nutzen.",
                       "Long lookback + Automatic: Alt-Tab leaves gaps. For admin evidence use “Whole monitor” or “Specific window”.")
        };
        _autoPanel.Children.Add(_autoLongWarn);

        // Window panel: shared window picker.
        _windowPanel = new StackPanel { Margin = new Thickness(24, 6, 0, 0) };
        _windowBox = new ComboBox { MinWidth = 320, Margin = new Thickness(0, 0, 0, 6) };
        RefreshWindowList();
        _windowBox.SelectionChanged += (_, _) =>
        {
            if (_windowBox.SelectedItem is WindowChoice wc)
            {
                if (wc.ProcessName == host.Settings.Current.Capture.TargetProcessName) return;
                host.Settings.Current.Capture.TargetProcessName = wc.ProcessName;
                host.Settings.Save();
                host.StartGameWatcherIfNeeded();
                host.ReplayBuffer.RequestRestart();
                Refresh();
            }
        };
        var refreshBtn = new Button { Content = L.T("Fensterliste aktualisieren", "Refresh window list"), Margin = new Thickness(0, 0, 0, 0) };
        refreshBtn.Click += (_, _) => RefreshWindowList();
        _windowPanel.Children.Add(_windowBox);
        _windowPanel.Children.Add(refreshBtn);
        _windowPanel.Children.Add(new TextBlock
        {
            Style = (Style)FindResource("MutedStyle"), Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap,
            Text = L.T("Pinnt ausschließlich auf das gewählte Programm, sobald es läuft — ideal für dein Hauptspiel. Fenstergröße ändern (z. B. Vollbild umschalten) beendet den bisherigen Rückblick.",
                       "Pins exclusively to the chosen program as soon as it runs — ideal for your main game. Resizing the window (e.g. toggling fullscreen) ends the previous lookback.")
        });

        // Monitor panel: monitor dropdown.
        _monitorPanel = new StackPanel { Margin = new Thickness(24, 6, 0, 0) };
        _monitorBox = new ComboBox { MinWidth = 320 };
        RefreshMonitorList();
        _monitorBox.SelectionChanged += (_, _) =>
        {
            if (_rebuildingMonitors || _monitorBox.SelectedItem is not CaptureMonitorChoice choice) return;
            var capture = host.Settings.Current.Capture;
            if (choice.Value == MonitorRef.FromProfile(capture)) return;
            // The whole identity of the picked monitor (all empty for the automatic entry = the primary monitor).
            var pick = choice.Value;
            capture.MonitorDevicePath = pick?.DevicePath;
            capture.MonitorDeviceName = pick?.GdiName;
            capture.MonitorFriendlyName = pick?.FriendlyName;
            capture.MonitorEdidMfg = pick?.EdidMfg;
            capture.MonitorEdidProduct = pick?.EdidProduct;
            host.Settings.Save();
            host.ReplayBuffer.RequestRestart();
            // After this event: a "not connected" entry of the previous choice leaves the list.
            Dispatcher.BeginInvoke(new Action(RefreshMonitorList));
            Refresh();
        };
        _monitorPanel.Children.Add(_monitorBox);
        _monitorPanel.Children.Add(new TextBlock
        {
            Style = (Style)FindResource("MutedStyle"), Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap,
            Text = L.T("Nimmt einen ganzen Bildschirm auf — für Tutorials o.ä., bei denen alles auf dem Monitor drauf sein soll.",
                       "Captures an entire screen — for tutorials etc. where everything on the monitor should be included.")
        });

        modeStack.Children.Add(_autoPanel);
        modeStack.Children.Add(_windowPanel);
        modeStack.Children.Add(_monitorPanel);
        RowsContainer.Children.Add(MakeCard(L.T("Ziel", "Target"), L.T("Was aufgenommen wird.", "What gets recorded."), modeStack));

        // ---- Audio coupling ----
        var coupleBox = new CheckBox
        {
            Content = GameAudioNotice.CoupleLabel + L.T(" (empfohlen)", " (recommended)"),
            IsChecked = host.Settings.Current.Capture.CoupleAudio,
            Foreground = (Brush)FindResource("TextBrush")
        };
        coupleBox.Checked += (_, _) => SetCouple(true);
        coupleBox.Unchecked += (_, _) => SetCouple(false);
        var audioStack = new StackPanel();
        audioStack.Children.Add(coupleBox);
        audioStack.Children.Add(new TextBlock
        {
            Style = (Style)FindResource("MutedStyle"), Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap,
            Text = L.T("An: es wird nur der Ton des aufgenommenen Programms mitgeschnitten (Discord & Co. bleiben draußen). Aus: es gelten die Einstellungen im Audio-Tab. Mikro wird separat im Audio-Tab geregelt.",
                       "On: only the recorded program's audio is captured (Discord & co. stay out). Off: the Audio tab settings apply. The microphone is configured separately in the Audio tab.")
        });
        RowsContainer.Children.Add(MakeCard(L.T("Ton", "Audio"), L.T("Woher der Clip-Ton kommt.", "Where the clip audio comes from."), audioStack));

        // ---- Actions ----
        var actions = new UniformGrid { Columns = 2, Rows = 2, Margin = new Thickness(0, 2, 0, 0) };
        AddAction(HotkeyActions.SaveReplay, true, false, async h => await h.ReplayBuffer.SaveLastAsync());
        AddAction(HotkeyActions.ToggleRecording, false, true, async h => await h.ToggleRecordingAsync());
        // Screenshot hides the whole overlay centrally (ScreenshotService.OverlayHider), so no local hideFirst.
        AddAction(HotkeyActions.Screenshot, false, false, async h => await h.Screenshots.CaptureAsync());
        AddAction(HotkeyActions.ToggleBuffer, false, false, async h => await h.ToggleReplayBufferAsync());
        RowsContainer.Children.Add(MakeCard(L.T("Aktionen", "Actions"), L.T("Per Klick oder Hotkey.", "Via click or hotkey."), actions));

        void AddAction(string id, bool accent, bool hide, Func<AppHost, System.Threading.Tasks.Task> execute)
        {
            var button = MakeActionButton("", accent, hide, execute);
            _actionButtons[id] = button;
            actions.Children.Add(button);
        }
    }

    private static string AutoHelp(string recordingKey, string clipKey) => L.T(
        $"Freecam: Das Ziel folgt automatisch dem Fenster, das du anklickst (nach ~1,5 s Verweilzeit). Klickst du auf Arma, steht hier Arma — ohne manuelles Umstellen.\n\nLaufende Aufnahmen sind davon unberührt: Eine gestartete manuelle Aufnahme ({recordingKey}) bleibt bei ihrem Fenster, und ein gespeicherter Clip ({clipKey}) enthält nur das gepinnte Fenster; Zeit in anderen Fenstern fehlt und wird als Lücke (Kapitel + Notiz) markiert.\n\nFür ein festes Stammspiel, das NIE wechseln soll (auch nicht beim Fokuswechsel), nutze den Fenster-Modus.",
        $"Freecam: the target automatically follows the window you click (after ~1.5 s dwell). Click into Arma and it reads Arma — no manual switching.\n\nRunning captures are untouched: a started manual recording ({recordingKey}) stays on its window, and a saved clip ({clipKey}) only contains the pinned window; time spent in other windows is missing and marked as a gap (chapter + note).\n\nFor one main game that must NEVER switch (not even on focus change), use Window mode.");

    private void SetMode(CaptureMode mode)
    {
        var host = App.Host; if (host is null) return;
        if (host.Settings.Current.Capture.Mode == mode) return;
        host.Settings.Current.Capture.Mode = mode;
        host.Settings.Save();
        UpdatePickerVisibility();
        host.StartGameWatcherIfNeeded();
        host.ReplayBuffer.RequestRestart();
        Refresh();
    }

    private void SetCouple(bool on)
    {
        var host = App.Host; if (host is null) return;
        if (host.Settings.Current.Capture.CoupleAudio == on) return;
        host.Settings.Current.Capture.CoupleAudio = on;
        host.Settings.Save();
        host.ReplayBuffer.RequestRestart();
        Refresh();
    }

    private void UpdatePickerVisibility()
    {
        var host = App.Host; if (host is null) return;
        var mode = host.Settings.Current.Capture.Mode;
        if (_autoPanel != null) _autoPanel.Visibility = mode == CaptureMode.Auto ? Visibility.Visible : Visibility.Collapsed;
        if (_windowPanel != null) _windowPanel.Visibility = mode == CaptureMode.Window ? Visibility.Visible : Visibility.Collapsed;
        if (_monitorPanel != null) _monitorPanel.Visibility = mode == CaptureMode.Monitor ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshWindowList()
    {
        var host = App.Host; if (host is null || _windowBox is null) return;
        var saved = host.Settings.Current.Capture.TargetProcessName;
        _windowBox.Items.Clear();
        WindowChoice? toSelect = null;
        foreach (var w in CaptureTargetResolver.ListWindowedProcesses())
        {
            var choice = new WindowChoice(w.ProcessName, $"{w.Title}  ({w.ProcessName})");
            _windowBox.Items.Add(choice);
            if (w.ProcessName == saved) toSelect = choice;
        }
        if (toSelect == null && !string.IsNullOrEmpty(saved))
        {
            var placeholder = new WindowChoice(saved, $"{saved}  ({L.T("nicht aktiv", "not running")})");
            _windowBox.Items.Add(placeholder);
            toSelect = placeholder;
        }
        _windowBox.DisplayMemberPath = nameof(WindowChoice.Display);
        if (toSelect != null) _windowBox.SelectedItem = toSelect;
        else if (_windowBox.Items.Count > 0) _windowBox.SelectedIndex = 0;
    }

    /// <summary>
    /// Monitors as Windows names them, from the cached topology (no device per call), with the saved one selected - also
    /// while it is not connected ("X (nicht verbunden)").
    /// </summary>
    private void RefreshMonitorList()
    {
        var host = App.Host; if (host is null || _monitorBox is null) return;
        var (items, selected) = CaptureMonitorList.Build(DisplayTopologyCache.Shared.Get(),
                                                         MonitorRef.FromProfile(host.Settings.Current.Capture));
        _rebuildingMonitors = true;
        try
        {
            _monitorBox.Items.Clear();
            foreach (var item in items) _monitorBox.Items.Add(item);
            _monitorBox.DisplayMemberPath = nameof(CaptureMonitorChoice.Display);
            _monitorBox.SelectedIndex = selected;
        }
        finally { _rebuildingMonitors = false; }
    }

    private void Refresh()
    {
        // Skip the (process-enumerating) work while the overlay is hidden.
        if (!IsVisible) return;
        var host = App.Host;
        if (host is null || _targetText is null) return;
        var settings = host.Settings.Current;
        string clipKey = ClipActions.BindingHint(settings, HotkeyActions.SaveReplay);
        string recordingKey = ClipActions.BindingHint(settings, HotkeyActions.ToggleRecording);
        string bufferKey = ClipActions.BindingHint(settings, HotkeyActions.ToggleBuffer);
        foreach (var (id, button) in _actionButtons)
        {
            string label = id switch
            {
                HotkeyActions.SaveReplay => L.T("Clip speichern", "Save clip"),
                HotkeyActions.ToggleRecording => L.T("Aufnahme", "Recording"),
                HotkeyActions.Screenshot => "Screenshot",
                _ => L.T("Buffer ein/aus", "Buffer on/off")
            };
            button.Content = label + "  (" + ClipActions.BindingHint(host.Settings.Current, id) + ")";
        }
        if (_autoHelp is not null) _autoHelp.Text = AutoHelp(recordingKey, clipKey);
        if (_diagnosticsText is not null)
        {
            string readiness = host.IsDetectingCodecs
                ? L.T("Aufnahme wird vorbereitet: verfügbare Encoder werden geprüft.", "Preparing capture: checking available encoders.")
                : host.ReplayBuffer.IsRunning
                    ? L.T($"Encoder aktiv · {settings.Video.Codec}", $"Encoder active · {settings.Video.Codec}")
                    : L.T("Replay pausiert. Mit Buffer ein/aus starten.", "Replay paused. Use Buffer on/off to start.");
            if (host.LastCaptureError is { } problem) readiness += "\n" + problem;
            string? audioWarning = host.ManualRecording.IsRecording ? host.ManualRecording.AudioWarning
                : host.ReplayBuffer.IsRunning ? host.ReplayBuffer.AudioWarning : null;
            if (audioWarning is not null)
                readiness += L.T($"\nAudioquelle nicht verfügbar: {audioWarning}", $"\nAudio source unavailable: {audioWarning}");
            if (host.Settings.PersistenceError is not null)
                readiness += L.T("\nEinstellungen konnten nicht gespeichert werden. Änderungen sind nur vorübergehend.",
                                 "\nSettings could not be saved. Changes are temporary.");
            _diagnosticsText.Text = readiness;
        }

        // What Ctrl+F9 would capture right now (fresh resolve of the current profile; the
        // topology comes from the cache, so this 1-s tick creates no device).
        CaptureTargetResolver.CapturePlan? preview = null;
        string? previewError = null;
        try { preview = CaptureTargetResolver.Resolve(host.Settings.Current.Capture, host.Settings.Current); }
        catch (InvalidOperationException ex) { previewError = ex.Message; }
        // What F9 captures (the pinned buffer plan, if running).
        var bufferPlan = host.ReplayBuffer.CurrentPlan;

        _targetText.Text = bufferPlan?.VideoLabel ?? preview?.VideoLabel ?? previewError ?? "";
        _audioText!.Text = L.T("Ton: ", "Audio: ") + (bufferPlan?.AudioLabel ?? preview?.AudioLabel ?? "—");

        // Live line in the Automatik panel: what a capture started RIGHT NOW
        // would grab (the resolver already excludes this overlay itself, so this
        // shows the window/monitor behind it).
        if (_autoLiveText != null)
        {
            string prefix = L.T("Jetzt im Vordergrund: ", "Currently in foreground: ");
            _autoLiveText.Text = preview is not { } p ? $"{prefix}{previewError}"
                : p.TargetProcess != null ? $"{prefix}{p.TargetProcess} → {p.Source.Label}"
                : $"{prefix}{p.Source.Label}";
        }

        if (_autoLongWarn != null)
            _autoLongWarn.Visibility = host.ReplayBuffer.EffectiveDurationSeconds >= DurationText.LongClipSeconds
                ? Visibility.Visible : Visibility.Collapsed;

        // Both F9 and Strg+F9 use the pinned target; a divergence only exists
        // transiently (freecam dwell) or when a fresh resolve differs — be
        // honest about it then.
        if (bufferPlan is { } bp && preview is { } pv && bp.VideoLabel != pv.VideoLabel)
        {
            _noteText!.Text = L.T(
                $"Manuelle Aufnahme ({recordingKey}): {pv.VideoLabel}. Replay-Clips bleiben beim Ziel oben.",
                $"Manual recording ({recordingKey}): {pv.VideoLabel}. Replay clips stay on the target above.");
            _noteText.Visibility = Visibility.Visible;
        }
        else
        {
            _noteText!.Visibility = Visibility.Collapsed;
        }

        if (host.ReplayBuffer.IsRunning)
        {
            _bufferDot!.Fill = new SolidColorBrush(Green);
            string avail = DurationText.FormatActual(host.ReplayBuffer.AvailableSeconds());
            string limited = host.ReplayBuffer.DiskLimited ? L.T(" (gekürzt: wenig Platz)", " (shortened: low space)")
                           : host.ReplayBuffer.MemoryLimited ? L.T(" (gekürzt: wenig Arbeitsspeicher)", " (shortened: low RAM)") : "";
            string storage = host.ReplayBuffer.StorageLine is { } line ? " · " + line : "";
            // The "shortened" hint belongs to the ring value ({avail}), so it sits right behind it; F9 may save less
            // (a game's own length) - the note comes after.
            string shorter = host.F9StatusNote() is { } note ? " · " + note : "";
            _bufferText!.Text = L.T($"Buffer aktiv · {avail} verfügbar{limited} · Clip speichern ({clipKey}){shorter}{storage}",
                                    $"Buffer active · {avail} available{limited} · Save clip ({clipKey}){shorter}{storage}");
        }
        else
        {
            _bufferDot!.Fill = new SolidColorBrush(Grey);
            _bufferText!.Text = L.T($"Buffer aus · Start ({bufferKey})", $"Buffer off · Start ({bufferKey})");
        }

        if (host.ManualRecording.IsRecording)
        {
            _recDot!.Fill = new SolidColorBrush(Color.FromRgb(0xE0, 0x4E, 0x4E));
            var dur = host.ManualRecording.StartedAt is { } s ? (DateTime.Now - s).ToString(@"mm\:ss") : "00:00";
            _recText!.Text = L.T($"Aufnahme läuft · {dur}", $"Recording · {dur}");
            _recDot.Visibility = Visibility.Visible;
            _recText.Visibility = Visibility.Visible;
        }
        else
        {
            _recDot!.Visibility = Visibility.Collapsed;
            _recText!.Visibility = Visibility.Collapsed;
        }
    }

    // ---- UI helpers ----

    private Button MakeActionButton(string text, bool accent, bool hideFirst, Func<AppHost, System.Threading.Tasks.Task> action)
    {
        var b = new Button { Content = text, Margin = new Thickness(4) };
        if (accent) b.Style = (Style)FindResource("AccentButton");
        b.Click += async (_, _) =>
        {
            var host = App.Host; if (host is null) return;
            if (hideFirst)
            {
                // So the capture reflects the game, not this overlay.
                Window.GetWindow(this)?.Hide();
                await System.Threading.Tasks.Task.Delay(180);
            }
            try { await action(host); } catch (Exception ex) { Logger.Error("Capture action failed", ex); }
        };
        return b;
    }

    private RadioButton MakeRadio(string text) => new()
    {
        Content = text,
        GroupName = "CaptureMode",
        Foreground = (Brush)FindResource("TextBrush"),
        Margin = new Thickness(0, 0, 0, 4)
    };

    private FrameworkElement MakeCard(string title, string description, FrameworkElement content)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 14, Foreground = (Brush)FindResource("TextBrush") });
        stack.Children.Add(new TextBlock { Text = description, Style = (Style)FindResource("MutedStyle"), Margin = new Thickness(0, 2, 0, 10) });
        stack.Children.Add(content);
        return new Border
        {
            Background = (Brush)FindResource("PanelBrush"),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(16, 12, 16, 14),
            Margin = new Thickness(0, 0, 0, 10),
            Child = stack
        };
    }

    private FrameworkElement MakeIconRow(System.Windows.Shapes.Ellipse dot, TextBlock text)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
        sp.Children.Add(dot);
        sp.Children.Add(text);
        return sp;
    }

    private System.Windows.Shapes.Ellipse MakeDot() => new()
    {
        Width = 12, Height = 12, VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 0, 10, 0), Fill = new SolidColorBrush(Grey)
    };

    private TextBlock MakeRowText() => new()
    {
        Foreground = (Brush)FindResource("TextBrush"), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap
    };

    private sealed record WindowChoice(string ProcessName, string Display);
}
