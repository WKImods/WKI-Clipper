using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Media;
using WKI_Clipper.Services;

namespace WKI_Clipper.Views;

[SupportedOSPlatform("windows")]
public partial class AboutView : UserControl
{
    private readonly AutoStartService _autoStart = new();
    private System.Windows.Controls.CheckBox? _autoStartBox;
    private TextBlock? _ffmpegStatus;

    public AboutView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (InfoContainer.Children.Count > 0) return;
        var host = App.Host;
        if (host is null) return;

        HeadingText.Text = L.T("Über WKI Clipper", "About WKI Clipper");

        // ---- Language / Sprache ----
        var langStack = new StackPanel();
        var langBox = new System.Windows.Controls.ComboBox { MinWidth = 220 };
        langBox.Items.Add("Deutsch");
        langBox.Items.Add("English");
        langBox.SelectedIndex = host.Settings.Current.Behavior.Language == Models.AppLanguage.English ? 1 : 0;
        var langNote = new TextBlock
        {
            Style = (Style)FindResource("MutedStyle"),
            Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Text = L.T("Wird sofort in allen Fenstern übernommen.",
                       "Applied immediately across all windows.")
        };
        langBox.SelectionChanged += (_, _) =>
        {
            var newLang = langBox.SelectedIndex == 1 ? Models.AppLanguage.English : Models.AppLanguage.Deutsch;
            if (newLang == host.Settings.Current.Behavior.Language) return;
            host.Settings.Current.Behavior.Language = newLang;
            // Save → L.Init → L.LanguageChanged → WidgetHost/TrayHost rebuild live.
            host.Settings.Save();
        };
        langStack.Children.Add(langBox);
        langStack.Children.Add(langNote);
        InfoContainer.Children.Add(SectionCard(L.T("Sprache / Language", "Language / Sprache"), langStack));

        InfoContainer.Children.Add(BuildDiscordCard(host));

        // App info
        InfoContainer.Children.Add(Card(
            "App",
            new (string, string)[]
            {
                ("Version",    GetVersion()),
                ("Settings",   host.Settings.SettingsFilePath),
                ("Log",        Logger.Path),
                ("Buffer",     SettingsService.ExpandPath(host.Settings.Current.Output.BufferFolder)),
            }));

        // System info
        var primary = Screen.PrimaryScreen;
        var screenInfo = primary != null
            ? L.T($"{primary.Bounds.Width} × {primary.Bounds.Height} (primär), insgesamt {Screen.AllScreens.Length} Monitor(e)",
                  $"{primary.Bounds.Width} × {primary.Bounds.Height} (primary), {Screen.AllScreens.Length} monitor(s) total")
            : L.T("(unbekannt)", "(unknown)");

        InfoContainer.Children.Add(Card(
            "System",
            new (string, string)[]
            {
                ("Windows",     Environment.OSVersion.VersionString),
                (L.T("Bildschirme", "Displays"), screenInfo),
                ("CPU",         Environment.ProcessorCount + L.T(" logische Kerne", " logical cores")),
            }));

        // FFmpeg status
        var ffmpegStack = new StackPanel();
        _ffmpegStatus = new TextBlock
        {
            Foreground = (Brush)FindResource("TextBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        };
        ffmpegStack.Children.Add(_ffmpegStatus);
        UpdateFFmpegStatus(host);

        var ffmpegPathBtn = new System.Windows.Controls.Button
        {
            Content = L.T("FFmpeg-Ordner öffnen", "Open FFmpeg folder"),
            Padding = new Thickness(10, 4, 10, 4),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left
        };
        ffmpegPathBtn.Click += (_, _) =>
        {
            var dir = Path.GetDirectoryName(host.FFmpeg.FFmpegPath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                try { Process.Start("explorer.exe", dir); } catch { }
        };
        ffmpegStack.Children.Add(ffmpegPathBtn);

        InfoContainer.Children.Add(SectionCard("FFmpeg", ffmpegStack));

        // Actions
        var actionsStack = new StackPanel();
        _autoStartBox = new System.Windows.Controls.CheckBox
        {
            Content = L.T("Mit Windows starten (Tray-Modus)", "Start with Windows (tray mode)"),
            IsChecked = _autoStart.IsEnabled(),
            Foreground = (Brush)FindResource("TextBrush"),
            Margin = new Thickness(0, 0, 0, 12)
        };
        _autoStartBox.Checked += (_, _) => _autoStart.SetEnabled(true);
        _autoStartBox.Unchecked += (_, _) => _autoStart.SetEnabled(false);
        actionsStack.Children.Add(_autoStartBox);

        var toastBox = new System.Windows.Controls.CheckBox
        {
            Content = L.T("Tray-Benachrichtigungen anzeigen", "Show tray notifications"),
            IsChecked = host.Settings.Current.Behavior.ShowToastNotifications,
            Foreground = (Brush)FindResource("TextBrush"),
            Margin = new Thickness(0, 0, 0, 12)
        };
        toastBox.Checked += (_, _) =>
        {
            host.Settings.Current.Behavior.ShowToastNotifications = true;
            host.Settings.Save();
        };
        toastBox.Unchecked += (_, _) =>
        {
            host.Settings.Current.Behavior.ShowToastNotifications = false;
            host.Settings.Save();
        };
        actionsStack.Children.Add(toastBox);

        var bufBox = new System.Windows.Controls.CheckBox
        {
            Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = L.T("Beim App-Start automatisch starten (wenn der Buffer unter Video eingeschaltet ist)",
                          "Start automatically with the app (if the buffer is switched on under Video)") },
            IsChecked = host.Settings.Current.Behavior.StartBufferOnLaunch,
            Foreground = (Brush)FindResource("TextBrush"),
            Margin = new Thickness(0, 0, 0, 12)
        };
        bufBox.Checked += (_, _) =>
        {
            host.Settings.Current.Behavior.StartBufferOnLaunch = true;
            host.Settings.Save();
        };
        bufBox.Unchecked += (_, _) =>
        {
            host.Settings.Current.Behavior.StartBufferOnLaunch = false;
            host.Settings.Save();
        };
        actionsStack.Children.Add(bufBox);

        var recIndBox = new System.Windows.Controls.CheckBox
        {
            Content = L.T("REC-Indikator während der Aufnahme zeigen (nicht im Video sichtbar)",
                          "Show a REC indicator while recording (never appears in the video)"),
            IsChecked = host.Settings.Current.Behavior.ShowRecordingIndicator,
            Foreground = (Brush)FindResource("TextBrush"),
            Margin = new Thickness(0, 0, 0, 12)
        };
        recIndBox.Checked += (_, _) => { host.Settings.Current.Behavior.ShowRecordingIndicator = true; host.Settings.Save(); };
        recIndBox.Unchecked += (_, _) => { host.Settings.Current.Behavior.ShowRecordingIndicator = false; host.Settings.Save(); };
        actionsStack.Children.Add(recIndBox);

        var btnRow = new WrapPanel();
        var openLogBtn = new System.Windows.Controls.Button
        {
            Content = L.T("Log öffnen", "Open log"), Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 8, 0)
        };
        openLogBtn.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("notepad.exe", "\"" + Logger.Path + "\"") { UseShellExecute = true }); } catch { }
        };
        btnRow.Children.Add(openLogBtn);

        var openSettingsDirBtn = new System.Windows.Controls.Button
        {
            Content = L.T("Settings-Ordner öffnen", "Open settings folder"), Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 8, 0)
        };
        openSettingsDirBtn.Click += (_, _) =>
        {
            try { Process.Start("explorer.exe", host.Settings.AppDataDir); } catch { }
        };
        btnRow.Children.Add(openSettingsDirBtn);

        var exitBtn = new System.Windows.Controls.Button
        {
            Content = L.T("App beenden", "Quit app"),
            Padding = new Thickness(10, 4, 10, 4),
            Background = (Brush)FindResource("DangerBrush"),
            Foreground = (Brush)System.Windows.Media.Brushes.White
        };
        exitBtn.Click += (_, _) => Application.Current.Shutdown();
        btnRow.Children.Add(exitBtn);

        actionsStack.Children.Add(btnRow);

        InfoContainer.Children.Add(SectionCard(L.T("Einstellungen & Aktionen", "Settings & actions"), actionsStack));
    }

    /// <summary>
    /// The two size targets behind the gallery's "Discord ..." entries, and whether a running game holds
    /// a compress back.
    /// </summary>
    private FrameworkElement BuildDiscordCard(AppHost host)
    {
        var discord = host.Settings.Current.Discord;
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Style = (Style)FindResource("MutedStyle"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
            Text = L.T("Im „…“-Menü jedes Clips: auf diese Größe komprimieren, in „Komprimiert <Größe>“ ablegen und in die Zwischenablage legen (Strg+V in Discord). "
                       + "Discord: kostenlos 20 MB, Nitro Basic 50 MB, Nitro bis 1 GB (Stand 10/2026).",
                       "In the “…” menu of every clip: compress to this size, store it in “Komprimiert <size>” and copy it to the clipboard (Ctrl+V in Discord). "
                       + "Discord: free 20 MB, Nitro Basic 50 MB, Nitro up to 1 GB (as of 10/2026).")
        });

        stack.Children.Add(TargetRow(L.T("Kleines Ziel", "Small target"), discord.SmallTargetBytes, bytes =>
        {
            discord.SmallTargetBytes = bytes;
            host.Settings.Save();
        }));
        stack.Children.Add(TargetRow(L.T("Großes Ziel", "Large target"), discord.LargeTargetBytes, bytes =>
        {
            discord.LargeTargetBytes = bytes;
            host.Settings.Save();
        }));

        var onlyNoGame = new System.Windows.Controls.CheckBox
        {
            Content = L.T("Nur komprimieren, wenn kein Spiel im Vordergrund läuft", "Only compress while no game is in the foreground"),
            IsChecked = discord.OnlyWhenNoGame,
            Foreground = (Brush)FindResource("TextBrush"),
            ToolTip = L.T("Ein Auftrag – und jeder weitere Versuch oder Durchgang – startet erst, wenn kein Spiel im Vordergrund läuft (kostet sonst FPS). Ein gerade laufender Encode wird nicht unterbrochen.",
                          "A job - and each further attempt or pass - only starts while no game is in the foreground (compressing costs FPS). An encode that is already running is not interrupted."),
            Margin = new Thickness(0, 2, 0, 0)
        };
        onlyNoGame.Checked += (_, _) => { discord.OnlyWhenNoGame = true; host.Settings.Save(); };
        onlyNoGame.Unchecked += (_, _) => { discord.OnlyWhenNoGame = false; host.Settings.Save(); };
        stack.Children.Add(onlyNoGame);

        return SectionCard("Discord", stack);
    }

    /// <summary>A labelled drop-down of the preset sizes; a value outside the presets (hand-edited file) is listed too.</summary>
    private FrameworkElement TargetRow(string label, long current, Action<long> onChanged)
    {
        var sizes = DiscordCompressRules.TargetPresets.ToList();
        long effective = DiscordCompressRules.EffectiveTarget(current, sizes[1]);
        if (!sizes.Contains(effective)) { sizes.Add(effective); sizes.Sort(); }

        var box = new System.Windows.Controls.ComboBox { MinWidth = 160, HorizontalAlignment = System.Windows.HorizontalAlignment.Left };
        foreach (var bytes in sizes) box.Items.Add(new ComboBoxItem { Content = DiscordCompressRules.TargetLabel(bytes), Tag = bytes });
        box.SelectedIndex = sizes.IndexOf(effective);
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedItem is ComboBoxItem { Tag: long bytes }) onChanged(bytes);
        };

        var row = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        row.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = (Brush)FindResource("TextBrush"),
            Margin = new Thickness(0, 0, 0, 4)
        });
        row.Children.Add(box);
        return row;
    }
    private void UpdateFFmpegStatus(AppHost host)
    {
        if (_ffmpegStatus is null) return;
        if (!host.FFmpeg.IsAvailable())
        {
            _ffmpegStatus.Text = L.T("FFmpeg nicht gefunden! Installiere via:  winget install Gyan.FFmpeg",
                                     "FFmpeg not found! Install via:  winget install Gyan.FFmpeg");
            _ffmpegStatus.Foreground = (Brush)FindResource("DangerBrush");
            return;
        }
        _ffmpegStatus.Text = $"FFmpeg: {host.FFmpeg.FFmpegPath}\n\n{L.T("Verfügbare Codecs:", "Available codecs:")}\n  " +
            string.Join("\n  ", host.AvailableCodecs.Select(c => "• " + c.Label + "  ›  " + c.FFmpegName));
    }

    private FrameworkElement Card(string title, (string label, string value)[] rows)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = System.Windows.FontWeights.SemiBold,
            FontSize = 14,
            Foreground = (Brush)FindResource("TextBrush"),
            Margin = new Thickness(0, 0, 0, 8)
        });
        foreach (var (label, value) in rows)
        {
            var grid = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var lblTb = new TextBlock
            {
                Text = label,
                Foreground = (Brush)FindResource("MutedBrush"),
                VerticalAlignment = VerticalAlignment.Top
            };
            Grid.SetColumn(lblTb, 0); grid.Children.Add(lblTb);

            var valTb = new TextBlock
            {
                Text = value,
                Foreground = (Brush)FindResource("TextBrush"),
                TextWrapping = TextWrapping.Wrap,
                FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas, monospace"),
                FontSize = 12
            };
            Grid.SetColumn(valTb, 1); grid.Children.Add(valTb);
            stack.Children.Add(grid);
        }
        return SectionCard(null, stack);
    }

    private FrameworkElement SectionCard(string? title, FrameworkElement content)
    {
        var stack = new StackPanel();
        if (title != null)
        {
            stack.Children.Add(new TextBlock
            {
                Text = title,
                FontWeight = System.Windows.FontWeights.SemiBold,
                FontSize = 14,
                Foreground = (Brush)FindResource("TextBrush"),
                Margin = new Thickness(0, 0, 0, 8)
            });
        }
        stack.Children.Add(content);
        return new Border
        {
            Background = (Brush)FindResource("PanelBrush"),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(14, 12, 14, 14),
            Margin = new Thickness(0, 4, 0, 8),
            Child = stack
        };
    }

    private static string GetVersion()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var ver = asm.GetName().Version;
            return ver?.ToString(3) ?? "0.0.0";
        }
        catch { return "0.0.0"; }
    }
}
