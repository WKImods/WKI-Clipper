using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WKI_Clipper.Services;
using Image = System.Windows.Controls.Image;
using Orientation = System.Windows.Controls.Orientation;

namespace WKI_Clipper.Views;

// Use a normal WPF window so the widget's layered composition does not force software video rendering.
internal sealed class MediaPreviewWindow : Window
{
    private static readonly Dictionary<string, MediaPreviewWindow> OpenWindows = new(StringComparer.OrdinalIgnoreCase);
    private readonly MediaEntry _entry;
    private readonly MediaPreviewService _previews;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _positionTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly DispatcherTimer _openTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private readonly MediaElement _video = new()
    {
        LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Manual, Stretch = Stretch.Uniform,
        ScrubbingEnabled = true, Volume = 0.8, Visibility = Visibility.Collapsed
    };
    private readonly CroppedVideo _picture;
    private readonly Image _still = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
    private readonly TextBlock _details = new();
    private readonly TextBlock _clock = new() { Margin = new Thickness(8, 0, 0, 0) };
    private readonly Button _play = new() { IsEnabled = false };
    private readonly Slider _seek = new() { Minimum = 0, Maximum = 1, IsEnabled = false, IsMoveToPointEnabled = true };
    private readonly Slider _volume = new() { Minimum = 0, Maximum = 1, Value = 0.8, Width = 90, Margin = new Thickness(8, 0, 0, 0) };
    private bool _syncingSeek;
    private bool _playing;
    private bool _playbackFailed;
    private bool _closed;
    private bool _atEnd;

    internal static void Open(Window? owner, AppHost host, MediaEntry entry, MediaPreviewService previews)
    {
        if (OpenWindows.TryGetValue(entry.FilePath, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        var window = new MediaPreviewWindow(host, entry, previews);
        if (owner?.IsVisible == true)
        {
            window.Owner = owner;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        OpenWindows.Add(entry.FilePath, window);
        window.Show();
    }

    internal static bool ClosesWithBoard(bool galleryPinned, bool galleryVisible) => !(galleryPinned && galleryVisible);

    /// <summary>A preview is owned by the gallery window, but hiding the owner would leave it over the game, playing on.</summary>
    internal static void CloseAll()
    {
        foreach (var window in OpenWindows.Values.ToArray()) window.Close();
    }

    private MediaPreviewWindow(AppHost host, MediaEntry entry, MediaPreviewService previews)
    {
        _entry = entry;
        _previews = previews;
        Title = entry.FileName;
        Width = 900;
        Height = 620;
        MinWidth = 480;
        MinHeight = 340;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SetResourceReference(BackgroundProperty, "BgBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");

        var layout = new DockPanel { Margin = new Thickness(12) };
        var actions = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        actions.Children.Add(ActionButton(L.T("Extern öffnen", "Open externally"), () => OpenExternal(entry.FilePath)));
        if (entry.IsTrimmable)
            actions.Children.Add(ActionButton(L.T("Schneiden…", "Trim…"), () =>
            {
                Close(); // Release native playback's file handle before the editor opens.
                ClipEditorWindow.Open(host, entry.FilePath);
            }));
        if (!entry.IsImage)
        {
            var (small, large) = DiscordCompressRules.Targets(host.Settings.Current.Discord);
            foreach (var target in new[] { small, large }.Distinct())
                actions.Children.Add(ActionButton("Discord " + DiscordCompressRules.TargetLabel(target),
                    () => host.Discord.Start(entry.FilePath, target)));
        }
        DockPanel.SetDock(actions, Dock.Top);
        layout.Children.Add(actions);
        DockPanel.SetDock(_details, Dock.Top);
        _details.Text = ClipsView.FormatSize(entry.SizeBytes);
        layout.Children.Add(_details);
        DockPanel.SetDock(_status, Dock.Top);
        _status.Text = L.T("Vorschau wird geladen…", "Loading preview…");
        layout.Children.Add(_status);
        if (!entry.IsImage) AddPlaybackControls(layout);

        var canvas = new Grid { Background = Brushes.Black, ClipToBounds = true };
        canvas.Children.Add(_still);
        canvas.Children.Add(_picture = new CroppedVideo(_video));
        layout.Children.Add(canvas);
        Content = layout;

        _video.MediaOpened += (_, _) => OnMediaOpened();
        _video.MediaEnded += (_, _) => { _atEnd = true; SetPlaying(false); };
        _video.MediaFailed += (_, _) => OnPlaybackFailed();
        _openTimer.Tick += (_, _) => OnPlaybackFailed();
        _positionTimer.Tick += (_, _) => SyncPosition();
        Loaded += (_, _) => _ = LoadAsync();
        Closed += async (_, _) =>
        {
            _closed = true;
            _openTimer.Stop();
            _positionTimer.Stop();
            _video.Close();
            OpenWindows.Remove(entry.FilePath);
            using (_lifetime) await _lifetime.CancelAsync();
        };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    private void AddPlaybackControls(DockPanel layout)
    {
        var transport = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(transport, Dock.Bottom);
        _play.Content = L.T("Wiedergabe", "Play");
        _play.Margin = new Thickness(0, 0, 8, 0);
        _play.Click += (_, _) =>
        {
            if (_atEnd && _seek.IsEnabled) _seek.Value = 0;
            _atEnd = false;
            SetPlaying(!_playing);
        };
        transport.Children.Add(_play);
        DockPanel.SetDock(_volume, Dock.Right);
        AutomationProperties.SetName(_volume, L.T("Lautstärke", "Volume"));
        _volume.ValueChanged += (_, _) => _video.Volume = _volume.Value;
        transport.Children.Add(_volume);
        var label = new TextBlock { Text = L.T("Lautstärke", "Volume"), Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(label, Dock.Right);
        transport.Children.Add(label);
        DockPanel.SetDock(_clock, Dock.Right);
        transport.Children.Add(_clock);
        AutomationProperties.SetName(_seek, L.T("Wiedergabeposition", "Playback position"));
        _seek.ValueChanged += (_, _) =>
        {
            if (_syncingSeek || !_seek.IsEnabled) return;
            _atEnd = false;
            _video.Position = TimeSpan.FromSeconds(_seek.Value);
            UpdateClock();
        };
        transport.Children.Add(_seek);
        layout.Children.Add(transport);
    }

    private async Task LoadAsync()
    {
        var token = _lifetime.Token;
        try
        {
            var (exists, index) = await Task.Run(() => (File.Exists(_entry.FilePath),
                _entry.IsImage ? null : Mp4Index.TryRead(_entry.FilePath)), token);
            if (_closed) return;
            if (!exists)
            {
                _status.Text = L.T("Die Datei ist nicht mehr verfügbar.", "The file is no longer available.");
                return;
            }

            if (!_entry.IsImage)
            {
                if (index is not null) _picture.FileSize = new Size(index.Width, index.Height);
                _video.Visibility = Visibility.Visible;
                _video.Source = new Uri(_entry.FilePath, UriKind.Absolute);
                _openTimer.Start();
                _video.Play();
                _video.Pause();
            }

            var identity = _entry.Identity with { LargePreview = _entry.IsImage };
            var preview = await Task.Run(() => _previews.GetAsync(identity, token), token);
            if (_closed) return;
            _still.Source = DecodeFrame(preview.Png);
            var details = FormatDetails(preview.Probe);
            if (details.Length > 0) _details.Text += "  ·  " + details;
            if (_entry.IsImage)
            {
                _status.Text = _still.Source is null
                    ? L.T("Die Bildvorschau konnte nicht geladen werden.", "Could not load the image preview.")
                    : _entry.Kind == MediaKind.Gif ? L.T("GIF-Standbild", "GIF still frame") : "";
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_closed) return;
            Logger.Error("Media preview failed", ex);
            if (_entry.IsImage) _status.Text = L.T("Die Bildvorschau konnte nicht geladen werden.", "Could not load the image preview.");
            else OnPlaybackFailed();
        }
    }

    private void OnMediaOpened()
    {
        if (_closed || _playbackFailed) return;
        _openTimer.Stop();
        _video.Visibility = Visibility.Visible;
        _still.Visibility = Visibility.Collapsed;
        _status.Text = "";
        _play.IsEnabled = true;
        _video.Play();
        _video.Pause();
        if (_video.NaturalDuration.HasTimeSpan && _video.NaturalDuration.TimeSpan.TotalSeconds > 0)
        {
            _seek.Maximum = _video.NaturalDuration.TimeSpan.TotalSeconds;
            _seek.IsEnabled = true;
            SyncPosition();
        }
        _positionTimer.Start();
    }

    private void OnPlaybackFailed()
    {
        if (_closed || _playbackFailed) return;
        _playbackFailed = true;
        _openTimer.Stop();
        _positionTimer.Stop();
        _video.Close();
        _video.Visibility = Visibility.Collapsed;
        _still.Visibility = Visibility.Visible;
        _play.IsEnabled = _seek.IsEnabled = _volume.IsEnabled = false;
        _status.Text = _entry.IsTrimmable
            ? L.T("Windows konnte das Video nicht abspielen. Über „Schneiden…“ kannst du die Einzelbildvorschau des Editors öffnen.",
                "Windows could not play the video. Use Trim to open the editor's frame preview.")
            : L.T("Windows konnte das Video nicht abspielen. Du kannst es in einem anderen Player öffnen.",
                "Windows could not play the video. You can open it in another player.");
    }

    private void SetPlaying(bool playing)
    {
        if (_closed || _playbackFailed) return;
        _playing = playing;
        if (playing) _video.Play();
        else _video.Pause();
        _play.Content = playing ? L.T("Pause", "Pause") : L.T("Wiedergabe", "Play");
    }

    private void SyncPosition()
    {
        if (!_seek.IsEnabled || _seek.IsMouseCaptureWithin) return;
        _syncingSeek = true;
        _seek.Value = _atEnd ? _seek.Maximum : _video.Position.TotalSeconds;
        _syncingSeek = false;
        UpdateClock();
    }

    private void UpdateClock() => _clock.Text =
        $"{FormatTime(TimeSpan.FromSeconds(_seek.Value))} / {FormatTime(TimeSpan.FromSeconds(_seek.Maximum))}";

    private static string FormatTime(TimeSpan time) => time.TotalHours >= 1
        ? $"{(long)time.TotalHours}:{time.Minutes:D2}:{time.Seconds:D2}"
        : $"{time.Minutes}:{time.Seconds:D2}";

    internal static string FormatDetails(MediaProbe? probe)
    {
        if (probe is null) return "";
        var dimensions = probe.Width > 0 && probe.Height > 0 ? $"{probe.Width} × {probe.Height}" : "";
        var duration = probe.Duration is TimeSpan time && time > TimeSpan.Zero ? FormatTime(time) : "";
        return string.Join("  ·  ", new[] { dimensions, duration }.Where(value => value.Length > 0));
    }

    internal static BitmapSource? DecodeFrame(byte[]? png)
    {
        if (png is null) return null;
        try
        {
            using var stream = new MemoryStream(png, writable: false);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.StreamSource = stream;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException or FormatException)
        {
            return null;
        }
    }

    private static Button ActionButton(string text, Action action)
    {
        var button = new Button { Content = text, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 8, 4) };
        button.Click += (_, _) => action();
        return button;
    }

    internal static void OpenExternal(string path)
    {
        if (!File.Exists(path)) return;
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { Logger.Error("OpenFile failed: " + path, ex); }
    }
}
