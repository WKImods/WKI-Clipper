using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using WKI_Clipper.Services;

namespace WKI_Clipper.Views;

internal sealed class SystemAudioMixerView : UserControl
{
    private readonly ComboBox _endpointPicker = new();
    private readonly TextBlock _status = new();
    private readonly StackPanel _sessions = new();
    private readonly DispatcherTimer _pollTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromSeconds(1)
    };

    private readonly Dictionary<MixerSessionKey, SessionRow> _rows = [];
    private List<SessionLabel> _labels = [];
    private MixerEndpoint[] _endpoints = [];
    private SystemAudioMixer? _mixer;
    private Window? _window;
    private string? _selectedEndpoint;
    private bool _updating;
    private bool _writeFailed;

    public SystemAudioMixerView()
    {
        var panel = new StackPanel();
        panel.Children.Add(MutedText(L.T(
            "Regelt die Windows-Wiedergabe pro App auf dem gewählten Ausgabegerät. Die Lautstärke kann sich auch im Clip auswirken. Welche Quellen im Clip landen, stellst du unter Aufnahme ein.",
            "Adjusts Windows playback levels per app on the selected output device. These levels can also affect the clip. Use Recording to choose which sources go into the clip."),
            new Thickness(0, 0, 0, 8)));
        panel.Children.Add(MutedText(L.T(
            "Alle Sounds erfasst den Ton des für die Aufnahme gewählten Geräts. Spiel-Audio erfasst den gewählten Spielprozess, sobald er verfügbar ist. Mit separater Mikrofonspur bleiben Mikrofon und Wiedergabeton bei zwei aktiven Quellen auf eigenen Spuren.",
            "Capture all sounds uses the recording output device. Game audio captures the chosen game process when available. With a separate microphone track, the mic and playback audio are kept on separate tracks when both sources are enabled."),
            new Thickness(0, 0, 0, 14)));

        panel.Children.Add(new TextBlock { Text = L.T("Wiedergabegerät", "Playback device") });
        AutomationProperties.SetName(_endpointPicker, L.T("Wiedergabegerät", "Playback device"));
        _endpointPicker.Margin = new Thickness(0, 4, 0, 8);
        _endpointPicker.DisplayMemberPath = nameof(EndpointChoice.Name);
        _endpointPicker.SelectionChanged += (_, _) =>
        {
            if (_updating || _endpointPicker.SelectedItem is not EndpointChoice choice) return;
            _selectedEndpoint = choice.Id;
            _writeFailed = false;
            Refresh();
        };
        panel.Children.Add(_endpointPicker);

        _status.SetResourceReference(StyleProperty, "MutedStyle");
        _status.TextWrapping = TextWrapping.Wrap;
        _status.Margin = new Thickness(0, 0, 0, 8);
        panel.Children.Add(_status);
        panel.Children.Add(_sessions);

        Content = new ScrollViewer
        {
            Content = panel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        _pollTimer.Tick += (_, _) => Refresh();
        Loaded += (_, _) =>
        {
            _window = Window.GetWindow(this);
            if (_window is not null) _window.StateChanged += OnWindowStateChanged;
            UpdatePolling();
        };
        Unloaded += (_, _) =>
        {
            if (_window is not null) _window.StateChanged -= OnWindowStateChanged;
            _window = null;
            StopPolling();
        };
        IsVisibleChanged += (_, _) => UpdatePolling();
    }

    private static TextBlock MutedText(string text, Thickness margin)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = margin };
        block.SetResourceReference(StyleProperty, "MutedStyle");
        return block;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e) => UpdatePolling();

    private bool CanPoll => IsLoaded && IsVisible && _window?.WindowState != WindowState.Minimized;

    private void UpdatePolling()
    {
        if (!CanPoll)
        {
            StopPolling();
            return;
        }
        if (_mixer is not null) return;

        _mixer = new SystemAudioMixer(new SystemAudioMixerWindows());
        Refresh();
        _pollTimer.Start();
    }

    private void StopPolling()
    {
        _pollTimer.Stop();
        _mixer?.Dispose();
        _mixer = null;
        _writeFailed = false;
    }

    private void Refresh()
    {
        if (_mixer is null || !CanPoll) return;
        var snapshot = _mixer.Refresh(_selectedEndpoint);
        _updating = true;
        try
        {
            UpdateEndpoints(snapshot.Endpoints);
            UpdateSessions(snapshot.Sessions);
            _status.Text = snapshot.Status switch
            {
                MixerReadStatus.NoEndpoint => L.T("Kein Wiedergabegerät verfügbar.", "No playback device available."),
                MixerReadStatus.EndpointRemoved => L.T("Das gewählte Wiedergabegerät ist derzeit nicht verbunden.",
                    "The selected playback device is currently disconnected."),
                MixerReadStatus.Unavailable => L.T("Windows-Audiositzungen konnten nicht gelesen werden.",
                    "Windows audio sessions could not be read."),
                _ when snapshot.Sessions.Count == 0 => L.T("Auf diesem Gerät sind keine Apps mit einer Audiositzung geöffnet.",
                    "There are no apps with an audio session on this device."),
                _ when _writeFailed => L.T("Windows konnte die Änderung für diese Audiositzung nicht übernehmen.",
                    "Windows could not apply the change to this audio session."),
                _ when _selectedEndpoint is null => snapshot.Endpoints.FirstOrDefault(e => e.Id == snapshot.EndpointId)?.Name ?? "",
                _ => ""
            };
            _status.Visibility = _status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        finally { _updating = false; }
    }

    private void UpdateEndpoints(IReadOnlyList<MixerEndpoint> endpoints)
    {
        if (_endpointPicker.ItemsSource is not null && _endpoints.SequenceEqual(endpoints)) return;

        _endpoints = endpoints.ToArray();
        var choices = new List<EndpointChoice>
        {
            new(null, L.T("Windows-Standard", "Windows default"))
        };
        choices.AddRange(endpoints.Select(endpoint => new EndpointChoice(endpoint.Id, endpoint.Name)));
        if (_selectedEndpoint is not null && !choices.Any(choice => choice.Id == _selectedEndpoint))
            choices.Add(new(_selectedEndpoint, L.T("Gewähltes Gerät (getrennt)", "Selected device (disconnected)")));

        _endpointPicker.ItemsSource = choices;
        _endpointPicker.SelectedItem = choices.First(choice => choice.Id == _selectedEndpoint);
    }

    private void UpdateSessions(IReadOnlyList<MixerSession> sessions)
    {
        var groups = SystemAudioMixer.GroupByApp(sessions)
            .Select(group => (Title: AppLabel(group[0]), Sessions: group))
            .OrderBy(group => group.Title, StringComparer.CurrentCultureIgnoreCase);
        var labels = new List<SessionLabel>();
        foreach (var group in groups)
        {
            int number = 0;
            foreach (var session in group.Sessions.OrderBy(s => s.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                         .ThenBy(s => s.ProcessId).ThenBy(s => s.Key.InstanceId, StringComparer.Ordinal))
            {
                bool hasDistinctName = !string.IsNullOrWhiteSpace(session.DisplayName) &&
                    !string.Equals(group.Title, session.DisplayName, StringComparison.CurrentCultureIgnoreCase);
                string sessionName = L.T("Sitzung", "Session") + $" {++number}";
                string details = group.Sessions.Count > 1
                    ? hasDistinctName ? $"{session.DisplayName} · {sessionName}" : sessionName
                    : hasDistinctName ? session.DisplayName! : "";
                labels.Add(new(group.Title, details, session.Key));
            }
        }

        if (!_labels.SequenceEqual(labels))
        {
            _labels = labels;
            _sessions.Children.Clear();
            _rows.Clear();
            foreach (var group in labels.GroupBy(label => label.App))
            {
                var app = new StackPanel();
                app.Children.Add(new TextBlock { Text = group.Key, FontWeight = FontWeights.SemiBold });
                foreach (var label in group)
                {
                    if (label.Detail.Length != 0)
                        app.Children.Add(MutedText(label.Detail, new Thickness(0, 4, 0, 0)));
                    var row = AddSessionControls(app, label);
                    _rows.Add(label.Key, row);
                }
                var card = new Border
                {
                    Child = app,
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(12, 8, 12, 8),
                    Margin = new Thickness(0, 0, 0, 8)
                };
                card.SetResourceReference(Border.BackgroundProperty, "PanelBrush");
                _sessions.Children.Add(card);
            }
        }

        foreach (var session in sessions)
        {
            var row = _rows[session.Key];
            if (!row.Volume.IsMouseCaptureWithin)
                row.Volume.Value = session.Volume * 100;
            row.Muted.IsChecked = session.Muted;
        }
    }

    private SessionRow AddSessionControls(StackPanel app, SessionLabel label)
    {
        var volume = new Slider
        {
            Maximum = 100, SmallChange = 1, LargeChange = 10, IsMoveToPointEnabled = true,
            VerticalAlignment = VerticalAlignment.Center
        };
        string accessibleName = label.Detail.Length == 0 ? label.App : $"{label.App} · {label.Detail}";
        AutomationProperties.SetName(volume, $"{accessibleName} · {L.T("Lautstärke", "Volume")}");

        var percent = new TextBlock
        {
            Text = "0 %", Width = 50, VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Right, Margin = new Thickness(4, 0, 12, 0)
        };
        var muted = new CheckBox { Content = L.T("Stumm", "Mute"), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(muted, $"{accessibleName} · {L.T("Stumm", "Mute")}");

        bool pendingDrag = false;
        void SetVolume()
        {
            if (_updating || !CanPoll || _mixer is null) return;
            _writeFailed = !_mixer.SetVolume(label.Key, volume.Value / 100);
        }

        volume.ValueChanged += (_, _) =>
        {
            percent.Text = $"{volume.Value:F0} %";
            if (_updating) return;
            if (volume.IsMouseCaptureWithin) pendingDrag = true;
            else SetVolume();
        };
        volume.LostMouseCapture += (_, _) =>
        {
            if (!pendingDrag) return;
            pendingDrag = false;
            SetVolume();
        };
        muted.Click += (_, _) =>
        {
            if (!_updating && CanPoll && _mixer is not null)
                _writeFailed = !_mixer.SetMute(label.Key, muted.IsChecked == true);
        };

        var dock = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 4, 0, 4) };
        DockPanel.SetDock(muted, Dock.Right);
        DockPanel.SetDock(percent, Dock.Right);
        dock.Children.Add(muted);
        dock.Children.Add(percent);
        dock.Children.Add(volume);
        app.Children.Add(dock);
        return new(volume, muted);
    }

    private static string AppLabel(MixerSession session)
    {
        if (session.IsSystemSounds) return L.T("Systemsounds", "System sounds");
        if (!string.IsNullOrWhiteSpace(session.AppName)) return session.AppName;
        if (!string.IsNullOrWhiteSpace(session.DisplayName)) return session.DisplayName;
        return session.ProcessId == 0
            ? L.T("Unbekannte App", "Unknown app")
            : $"{L.T("Prozess", "Process")} {session.ProcessId}";
    }

    private sealed record EndpointChoice(string? Id, string Name);
    private sealed record SessionLabel(string App, string Detail, MixerSessionKey Key);
    private sealed record SessionRow(Slider Volume, CheckBox Muted);
}
