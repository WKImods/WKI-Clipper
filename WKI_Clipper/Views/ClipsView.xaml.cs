using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using WKI_Clipper.Services;

namespace WKI_Clipper.Views;

public partial class ClipsView : UserControl
{
    private const int PageSize = 24;
    private static MediaPreviewService? _sharedPreviews;
    private readonly GalleryLoadSession _loads = new();
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private MediaLibrary? _library;
    private IReadOnlyList<MediaEntry> _matches = Array.Empty<MediaEntry>();
    private MediaSort _sort;
    private int _page;
    private bool _refreshPending;
    /// <summary>The next list shown starts on page 1: set by filter, search and sort, and kept until a list is rendered.</summary>
    private bool _resetPosition;
    /// <summary>A file changed while the gallery was hidden.</summary>
    private bool _stale;
    private long? _lastScanTicks;
    private long _notesRevision;
    private MediaFilter _filter = MediaFilter.All;
    private readonly Dictionary<MediaFilter, System.Windows.Controls.Button> _filterButtons = new();
    private string _search = "";
    private bool _favOnly;
    /// <summary>Selected game folder; null = all games.</summary>
    private string? _game;
    /// <summary>Label for files saved before per-game sorting existed (they sit in the base folder).</summary>
    private static string UnsortedLabel => L.T("Ohne Spiel (älter)", "No game (older)");
    private bool _rebuildingGameFilter;
    /// <summary>The status line of each row that can show a Discord compress (by file path), rebuilt with the rows.</summary>
    private readonly Dictionary<string, CompressStatusLine> _compressLines = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The note title of each row, rebuilt with the rows: a reload commits the ones being edited first.</summary>
    private readonly List<RowNoteTitle> _titles = new();
    /// <summary>A reload a background job asked for while a note was being typed waits here for the end of that edit.</summary>
    private readonly ReloadDeferral _reloadDeferral = new();

    public ClipsView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        IsVisibleChanged += (_, _) => OnVisibilityChanged();
    }

    // Before Loaded there is nothing to refresh: OnLoaded does the first scan.
    private void OnVisibilityChanged()
    {
        if (!IsLoaded || !IsVisible) return;
        var age = _lastScanTicks is long ticks ? TimeSpan.FromMilliseconds(Environment.TickCount64 - ticks) : (TimeSpan?)null;
        if (GalleryRefresh.OnShown(_stale, age) == GalleryRefreshAction.Load) RequestReload();
    }

    private void OnFilesChanged()
    {
        if (!IsLoaded) return;
        if (GalleryRefresh.OnFilesChanged(IsVisible) == GalleryRefreshAction.Load) RequestReload();
        else _stale = true;
    }

    // The save events arrive on background threads.
    private void OnReplaySaved(object? sender, ReplaySavedInfo info) => Dispatcher.BeginInvoke(new Action(OnFilesChanged));
    private void OnRecordingStopped(object? sender, RecordingResult result) => Dispatcher.BeginInvoke(new Action(OnFilesChanged));
    private void OnScreenshotSaved(object? sender, string path) => Dispatcher.BeginInvoke(new Action(OnFilesChanged));
    private void OnGifSaved(object? sender, string path) => Dispatcher.BeginInvoke(new Action(OnFilesChanged));
    private void OnRecordingContinued(object? sender, RecordingPart part) => Dispatcher.BeginInvoke(new Action(OnFilesChanged));

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var host = App.Host;
        if (host is null) return;

        if (FilterRow.Children.Count == 0)
        {
            RefreshBtn.Content = L.T("Aktualisieren", "Refresh");
            OpenClipsFolderBtn.Content = L.T("Clips-Ordner", "Clips folder");
            OpenShotsFolderBtn.Content = L.T("Screenshots-Ordner", "Screenshots folder");
            SearchBox.ToolTip = L.T("Nach Dateiname oder Notiz suchen…", "Search by file name or note…");
            FavOnly.Content = L.T("★ Favoriten", "★ Favorites");
            BuildFilterButtons();
            SortBox.Items.Add(L.T("Neueste zuerst", "Newest first"));
            SortBox.Items.Add(L.T("Älteste zuerst", "Oldest first"));
            SortBox.Items.Add(L.T("Größte zuerst", "Largest first"));
            SortBox.Items.Add(L.T("Kleinste zuerst", "Smallest first"));
            SortBox.SelectedIndex = 0;
            System.Windows.Automation.AutomationProperties.SetName(SortBox, L.T("Sortierung", "Sort order"));
            SortBox.SelectionChanged += (_, _) =>
            {
                _sort = (MediaSort)SortBox.SelectedIndex;
                Reload(host, scan: false, reset: true);
            };
            PreviousPage.Content = L.T("Zurück", "Previous");
            NextPage.Content = L.T("Weiter", "Next");
            PreviousPage.Click += (_, _) => ChangePage(-1);
            NextPage.Click += (_, _) => ChangePage(1);
            RefreshBtn.Click += (_, _) =>
            {
                host.Discord.ClearFinished();   // failed compress jobs show their error until refreshed
                Reload(host);
            };
            OpenClipsFolderBtn.Click += (_, _) => OpenFolder(SettingsService.ExpandPath(host.Settings.Current.Output.ClipsFolder));
            OpenShotsFolderBtn.Click += (_, _) => OpenFolder(SettingsService.ExpandPath(host.Settings.Current.Output.ScreenshotsFolder));
        }

        _sharedPreviews ??= new MediaPreviewService(host.FFmpeg.FFmpegPath);

        // Progress and errors of Discord compress jobs arrive from a background thread.
        host.Discord.JobChanged -= OnCompressJobChanged;
        host.Discord.JobChanged += OnCompressJobChanged;
        // A finished cut of the clip editor is a new file next to its source.
        host.ClipCut.Finished -= OnCutFinished;
        host.ClipCut.Finished += OnCutFinished;
        // A row's "Löschen" took its file away.
        host.GalleryDelete.Removed -= OnFileRemoved;
        host.GalleryDelete.Removed += OnFileRemoved;
        // A new clip, GIF, recording (or a finished part of one) or screenshot.
        host.ReplayBuffer.ReplaySaved -= OnReplaySaved;
        host.ReplayBuffer.ReplaySaved += OnReplaySaved;
        host.ManualRecording.RecordingStopped -= OnRecordingStopped;
        host.ManualRecording.RecordingStopped += OnRecordingStopped;
        host.Screenshots.ScreenshotSaved -= OnScreenshotSaved;
        host.Screenshots.ScreenshotSaved += OnScreenshotSaved;
        host.ReplayBuffer.GifSaved -= OnGifSaved;
        host.ReplayBuffer.GifSaved += OnGifSaved;
        host.ManualRecording.RecordingContinued -= OnRecordingContinued;
        host.ManualRecording.RecordingContinued += OnRecordingContinued;
        Unloaded -= OnUnloaded;
        Unloaded += OnUnloaded;

        Reload(host);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _loads.Cancel();
        if (App.Host is { } host)
        {
            host.Discord.JobChanged -= OnCompressJobChanged;
            host.ClipCut.Finished -= OnCutFinished;
            host.GalleryDelete.Removed -= OnFileRemoved;
            host.ReplayBuffer.ReplaySaved -= OnReplaySaved;
            host.ManualRecording.RecordingStopped -= OnRecordingStopped;
            host.Screenshots.ScreenshotSaved -= OnScreenshotSaved;
            host.ReplayBuffer.GifSaved -= OnGifSaved;
            host.ManualRecording.RecordingContinued -= OnRecordingContinued;
        }
    }

    /// <summary>From a background thread: the editor saved a cut or moved an original to the Recycle Bin.</summary>
    private void OnCutFinished(string path)
    {
        Dispatcher.BeginInvoke(new Action(OnFilesChanged));
    }

    /// <summary>A row's file went to the Recycle Bin (or was deleted for good): its row goes, a note being typed elsewhere stays.</summary>
    private void OnFileRemoved(string path)
    {
        Dispatcher.BeginInvoke(new Action(OnFilesChanged));
    }

    private bool AnyNoteEditing() => _titles.Any(t => t.IsEditing);

    /// <summary>
    /// A reload because something happened in the background (a cut or a compress finished). While a note is being
    /// typed it waits for the end of that edit instead of making the box vanish; <see cref="OnNoteEditEnded"/> runs it.
    /// </summary>
    private void RequestReload()
    {
        if (IsLoaded && App.Host is { } host && _reloadDeferral.Request(AnyNoteEditing())) Reload(host);
    }

    private void OnNoteEditEnded()
    {
        if (_reloadDeferral.TakeIfDue(AnyNoteEditing()))
            Dispatcher.BeginInvoke(new Action(() => { if (App.Host is { } host) Reload(host); }));   // after this edit has closed completely
    }

    /// <summary>
    /// The notes file became readable with the edit that just ran: the rows built while it was locked show empty
    /// notes for files that have one. Rebuilding them (once this edit has closed) keeps the next edit from starting
    /// at a stale blank.
    /// </summary>
    private void ReloadIfRecovered(bool hadProblem)
    {
        if (hadProblem && App.Host?.GalleryMeta.HasProblem == false)
            Dispatcher.BeginInvoke(new Action(() => { if (App.Host is { } host) Reload(host); }));
    }

    private void OnSearchChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        _search = SearchBox.Text ?? "";
        if (App.Host != null && ItemsContainer != null) Reload(App.Host, scan: false, debounce: true, reset: true);
    }

    private void OnFavOnlyChanged(object sender, RoutedEventArgs e)
    {
        _favOnly = FavOnly.IsChecked == true;
        if (App.Host != null && ItemsContainer != null) Reload(App.Host, scan: false, reset: true);
    }

    private void OnGameFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_rebuildingGameFilter) return;
        _game = GameFilter.SelectedItem is ComboBoxItem { Tag: string g } ? g : null;
        if (App.Host != null && ItemsContainer != null) Reload(App.Host, scan: false, reset: true);
    }

    /// <summary>
    /// Refills the game dropdown from what is actually on disk, keeping the current choice
    /// if that game still exists. Tag "" means "files without a game folder".
    /// </summary>
    private void RebuildGameFilter(IEnumerable<string?> games)
    {
        _rebuildingGameFilter = true;
        try
        {
            GameFilter.Items.Clear();
            GameFilter.Items.Add(new ComboBoxItem { Content = L.T("Alle Spiele", "All games"), Tag = null });

            var distinct = games.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var g in distinct.Where(g => g != null).OrderBy(g => g, StringComparer.CurrentCultureIgnoreCase))
                GameFilter.Items.Add(new ComboBoxItem { Content = g, Tag = g });
            if (distinct.Contains(null))
                GameFilter.Items.Add(new ComboBoxItem { Content = UnsortedLabel, Tag = "" });

            var keep = GameFilter.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(i => string.Equals(i.Tag as string, _game, StringComparison.OrdinalIgnoreCase));
            if (keep is null) _game = null;   // selected game vanished (folder deleted/renamed)
            GameFilter.SelectedItem = keep ?? GameFilter.Items[0];
        }
        finally { _rebuildingGameFilter = false; }
    }

    private void BuildFilterButtons()
    {
        foreach (var f in new[] { MediaFilter.All, MediaFilter.Clips, MediaFilter.Recordings, MediaFilter.Screenshots, MediaFilter.Compressed })
        {
            var label = f switch
            {
                MediaFilter.All         => L.T("Alle", "All"),
                MediaFilter.Clips       => "Clips (F9)",
                MediaFilter.Recordings  => "Recordings",
                MediaFilter.Screenshots => "Screenshots",
                MediaFilter.Compressed  => L.T("Komprimiert", "Compressed"),
                _                  => f.ToString()
            };
            var btn = new System.Windows.Controls.Button
            {
                Content = label,
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(0, 0, 6, 0)
            };
            btn.Click += (_, _) =>
            {
                _filter = f;
                UpdateFilterButtonStates();
                if (App.Host != null) Reload(App.Host, scan: false, reset: true);
            };
            _filterButtons[f] = btn;
            FilterRow.Children.Add(btn);
        }
        UpdateFilterButtonStates();
    }

    internal static string EmptyText(Models.AppSettings settings)
    {
        string clip = ClipActions.BindingHint(settings, Models.HotkeyActions.SaveReplay);
        string shot = ClipActions.BindingHint(settings, Models.HotkeyActions.Screenshot);
        return L.T($"Keine Dateien gefunden. Taste für Clip: {clip} · für Screenshot: {shot}",
                   $"No files found. Clip key: {clip} · screenshot key: {shot}");
    }

    private void UpdateFilterButtonStates()
    {
        foreach (var kv in _filterButtons)
        {
            kv.Value.Background = kv.Key == _filter
                ? (Brush)FindResource("AccentBrush")
                : (Brush)FindResource("PanelBrush");
        }
    }

    private async void Reload(AppHost host, bool scan = true, bool debounce = false, bool reset = false)
    {
        if (!IsLoaded) return;
        CommitNotes();
        var token = _loads.Begin();
        _refreshPending |= scan;
        _resetPosition |= reset;
        PreviousPage.IsEnabled = NextPage.IsEnabled = false;
        CountText.Text = L.T("Medien werden geladen…", "Loading media…");

        try
        {
            if (debounce) await Task.Delay(TimeSpan.FromMilliseconds(250), token);
            var meta = host.GalleryMeta;
            if (_refreshPending || _library is null)
            {
                var clipsDir = SettingsService.ExpandPath(host.Settings.Current.Output.ClipsFolder);
                var shotsDir = SettingsService.ExpandPath(host.Settings.Current.Output.ScreenshotsFolder);
                MediaLibrary scanned;
                // Cleared at the start: a file saved while this scan runs marks the gallery stale again.
                _stale = false;
                _lastScanTicks = Environment.TickCount64;
                await _scanGate.WaitAsync(token);
                try
                {
                    await Task.Run(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        // Reload locked notes and migrate legacy file-name keys before selecting rows.
                        meta.Flush();
                        meta.EnsureMigrated(clipsDir, shotsDir);
                    }, token);
                    scanned = await MediaLibrary.ReadAsync(clipsDir, shotsDir, token);
                }
                finally { _scanGate.Release(); }

                if (!_loads.IsCurrent(token)) return;
                _library = scanned;
                _refreshPending = false;
                RebuildGameFilter(_library.Entries.Where(i => i.Kind != MediaKind.Compressed).Select(i => i.Game));
            }

            var library = _library;
            var filter = _filter;
            var game = _game;
            var search = _search;
            var favorites = _favOnly;
            var sort = _sort;
            var notesRevision = _notesRevision;
            var matches = await Task.Run(() => library.Query(filter, game, search, favorites, sort, meta.GetNote, meta.IsFavorite, token), token);
            if (!_loads.IsCurrent(token)) return;
            if (AnyNoteEditing())
            {
                _reloadDeferral.Request(true);
                return;
            }
            if (notesRevision != _notesRevision && !string.IsNullOrWhiteSpace(search))
            {
                Reload(host, scan: false);
                return;
            }
            _matches = matches;
            bool toTop = _resetPosition;
            _resetPosition = false;
            _page = GalleryRefresh.PageAfterReload(_page, _matches.Count, PageSize, toTop);
            RenderPage(token, toTop);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_loads.IsCurrent(token)) return;
            CountText.Text = L.T("Medien konnten nicht geladen werden.", "Could not load media.");
            Logger.Error("Gallery load failed", ex);
        }
    }

    private void CommitNotes()
    {
        _reloadDeferral.Done();
        foreach (var title in _titles.ToList())
            if (title.IsEditing) title.Commit();
    }

    private void ChangePage(int step)
    {
        CommitNotes();
        if (AnyNoteEditing()) return;
        _page += step;
        RenderPage(_loads.Begin(), toTop: true);
    }

    private void RenderPage(CancellationToken token, bool toTop)
    {
        // The new rows grow as their previews and details arrive; until then the list keeps its old height, so a
        // scroll position near the end is not clamped away.
        double scrollOffset = toTop ? 0 : ItemsScroll.VerticalOffset;
        ItemsContainer.MinHeight = scrollOffset > 0 ? ItemsContainer.ActualHeight : 0;
        _titles.Clear();
        ItemsContainer.Children.Clear();
        _compressLines.Clear();

        int offset = _page * PageSize;
        var rows = _matches.Skip(offset).Take(PageSize).Select(BuildRow).ToArray();
        foreach (var row in rows) ItemsContainer.Children.Add(row.Card);
        ItemsScroll.ScrollToVerticalOffset(scrollOffset);

        // Read on every render: the keys can be changed while the gallery exists.
        if (rows.Length == 0 && App.Host is { } app) EmptyHint.Text = EmptyText(app.Settings.Current);
        EmptyHint.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        CountText.Text = rows.Length == 0 ? L.T("0 Treffer", "0 matches")
            : L.T($"{offset + 1}–{offset + rows.Length} von {_matches.Count}",
                $"{offset + 1}–{offset + rows.Length} of {_matches.Count}");
        PreviousPage.IsEnabled = _page > 0;
        NextPage.IsEnabled = offset + rows.Length < _matches.Count;

        if (_library is { } library)
        {
            var free = string.Join("  ·  ", library.Volumes.Select(volume => volume.FreeBytes is long bytes
                ? L.T($"{volume.Name} {FormatSize(bytes)} frei", $"{volume.Name} {FormatSize(bytes)} free")
                : L.T($"{volume.Name} freier Platz unbekannt", $"{volume.Name} free space unknown")));
            StorageText.Text = L.T(
                $"{library.Entries.Count} Dateien  ·  {FormatSize(library.TotalBytes)}  ·  {free}",
                $"{library.Entries.Count} files  ·  {FormatSize(library.TotalBytes)}  ·  {free}");
        }

        UpdateMetaWarning();
        _ = LoadPreviewsAsync(rows, token);
    }

    private async Task LoadPreviewsAsync(IEnumerable<MediaRow> rows, CancellationToken token)
    {
        if (_sharedPreviews is not { } previews) return;
        try
        {
            foreach (var row in rows)
            {
                var preview = await Task.Run(() => previews.GetAsync(row.Entry.Identity, token), token);
                if (!_loads.IsCurrent(token)) return;
                if (MediaPreviewWindow.DecodeFrame(preview.Png) is { } bitmap)
                {
                    row.Thumbnail.Source = bitmap;
                    row.Badge.Visibility = Visibility.Collapsed;
                }
                row.Details.Text = MediaPreviewWindow.FormatDetails(preview.Probe);
                if (row.Details.Text.Length > 0) row.Details.Visibility = Visibility.Visible;
            }
            if (_loads.IsCurrent(token)) ItemsContainer.MinHeight = 0;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Logger.Error("Gallery thumbnail failed", ex); }
    }

    /// <summary>
    /// Notes can be evidence, so "not saved" must never go unnoticed: while the notes file cannot be
    /// read or written, a banner says so (edits stay in memory and are retried on the next refresh).
    /// </summary>
    private void UpdateMetaWarning()
    {
        var problem = App.Host?.GalleryMeta.HasProblem == true;
        MetaWarning.Visibility = problem ? Visibility.Visible : Visibility.Collapsed;
        if (problem)
            MetaWarningText.Text = L.T(
                "Notizen konnten nicht gespeichert oder gelesen werden — die Datei ist gesperrt oder defekt. Neue Eingaben bleiben im Speicher und werden beim nächsten Aktualisieren erneut gespeichert. Nicht beenden, bevor diese Meldung weg ist.",
                "Notes could not be saved or read — the file is locked or damaged. New entries stay in memory and are saved again on the next refresh. Do not quit before this message is gone.");
    }

    private sealed record MediaRow(MediaEntry Entry, Border Card, System.Windows.Controls.Image Thumbnail, TextBlock Badge, TextBlock Details);

    private MediaRow BuildRow(MediaEntry it)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // star
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // edit note
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // open
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // "…" menu

        // Icon / Kind badge
        var iconBg = new Border
        {
            Width = 106, Height = 64,
            CornerRadius = new CornerRadius(4),
            Background = (Brush)FindResource(it.Kind switch
            {
                MediaKind.Clip       => "AccentBrush",
                MediaKind.Recording  => "DangerBrush",
                MediaKind.Screenshot => "PanelHoverBrush",
                MediaKind.Gif        => "AccentDimBrush",
                MediaKind.Compressed => "SuccessBrush",
                _                    => "PanelBrush"
            }),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center
        };
        var badge = new TextBlock
        {
            Text = it.FileName[(it.FileName.LastIndexOf('.') + 1)..].ToUpperInvariant(),
            FontSize = 10,
            FontWeight = System.Windows.FontWeights.Bold,
            Foreground = (Brush)System.Windows.Media.Brushes.White,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var thumbnail = new System.Windows.Controls.Image { Stretch = Stretch.Uniform };
        var imagePanel = new Grid { ClipToBounds = true };
        imagePanel.Children.Add(badge);
        imagePanel.Children.Add(thumbnail);
        iconBg.Child = imagePanel;
        Grid.SetColumn(iconBg, 0);
        grid.Children.Add(iconBg);

        // Note (the row title, when there is one) + file name + meta
        var meta = App.Host?.GalleryMeta;
        var title = new RowNoteTitle(meta?.GetNote(it.Key) ?? "", text =>
        {
            bool hadProblem = App.Host?.GalleryMeta.HasProblem == true;
            var saved = App.Host?.GalleryMeta.SetNote(it.Key, text) ?? false;
            _notesRevision++;
            UpdateMetaWarning();
            ReloadIfRecovered(hadProblem);
            return saved;
        }, () =>
        {
            App.Host?.GalleryMeta.DiscardNoteEdit(it.Key);   // Esc after a failed save: take the edit back, write nothing
            _notesRevision++;
            UpdateMetaWarning();
        });
        _titles.Add(title);
        title.EditEnded += OnNoteEditEnded;
        var fileName = new TextBlock
        {
            Text = it.FileName,
            Foreground = (Brush)FindResource("TextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        // With a note the note is the title; the file name steps back to a plain line below it.
        void StyleFileName(bool hasNote)
        {
            fileName.FontWeight = hasNote ? System.Windows.FontWeights.Normal : System.Windows.FontWeights.SemiBold;
            fileName.FontSize = hasNote ? 12 : 13;
        }
        StyleFileName(title.Note.Length > 0);
        title.NoteChanged += note => StyleFileName(note.Length > 0);

        var textStack = new StackPanel { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        textStack.Children.Add(title);
        textStack.Children.Add(fileName);
        textStack.Children.Add(new TextBlock
        {
            Text = $"{(it.Game is { } g ? g + "  ·  " : "")}{it.CreatedAt:dd.MM.yyyy HH:mm:ss}  ·  {FormatSize(it.SizeBytes)}",
            Style = (Style)FindResource("MutedStyle")
        });

        var details = new TextBlock { Style = (Style)FindResource("MutedStyle"), Visibility = Visibility.Collapsed };
        textStack.Children.Add(details);

        // Progress / error of a Discord compress of this clip (hidden unless one is running or failed)
        var compressLine = new CompressStatusLine(this,
            cancel: () => App.Host?.Discord.Cancel(it.FilePath),
            dismiss: () => App.Host?.Discord.Dismiss(it.FilePath));
        _compressLines[it.FilePath] = compressLine;
        textStack.Children.Add(compressLine.Root);
        compressLine.Apply(App.Host?.Discord.Snapshot(it.FilePath));
        Grid.SetColumn(textStack, 1);
        grid.Children.Add(textStack);

        // Kind label
        var kindLabel = new TextBlock
        {
            Text = it.Kind switch
            {
                MediaKind.Clip       => "Clip",
                MediaKind.Recording  => "Recording",
                MediaKind.Screenshot => "Screenshot",
                MediaKind.Gif        => "GIF",
                MediaKind.Compressed => L.T("Komprimiert", "Compressed"),
                _                    => ""
            },
            Style = (Style)FindResource("MutedStyle"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 16, 0)
        };
        Grid.SetColumn(kindLabel, 2);
        grid.Children.Add(kindLabel);

        // Favorite star toggle
        var favBtn = new System.Windows.Controls.Button
        {
            Content = "★",
            FontSize = 15,
            Background = Brushes.Transparent,
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(0, 0, 2, 0),
            Foreground = (Brush)FindResource(meta != null && meta.IsFavorite(it.Key) ? "AccentBrush" : "MutedBrush"),
            ToolTip = L.T("Favorit", "Favorite")
        };
        favBtn.Click += (_, _) =>
        {
            if (App.Host is null) return;
            bool hadProblem = App.Host.GalleryMeta.HasProblem;
            App.Host.GalleryMeta.ToggleFavorite(it.Key);   // a failed save is kept in memory; the banner says so
            bool now = App.Host.GalleryMeta.IsFavorite(it.Key);
            favBtn.Foreground = (Brush)FindResource(now ? "AccentBrush" : "MutedBrush");
            UpdateMetaWarning();
            if (_favOnly) Reload(App.Host, scan: false);
            else ReloadIfRecovered(hadProblem);
        };
        Grid.SetColumn(favBtn, 3);
        grid.Children.Add(favBtn);

        // Edit note: the title turns into a text box
        var noteBtn = IconButton(IconGlyph.Edit, L.T("Notiz bearbeiten", "Edit note"));
        noteBtn.Click += (_, _) => title.BeginEdit();
        Grid.SetColumn(noteBtn, 4);
        grid.Children.Add(noteBtn);

        // Open button
        var openBtn = new System.Windows.Controls.Button
        {
            Content = L.T("Öffnen", "Open"),
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(0, 0, 4, 0)
        };
        openBtn.Click += (_, _) => OpenPreview(it);
        Grid.SetColumn(openBtn, 5);
        grid.Children.Add(openBtn);

        // Everything used less often lives behind "…" (also on right-click anywhere on the row)
        var menu = BuildRowMenu(it, title);
        var moreBtn = IconButton(IconGlyph.More, L.T("Weitere Aktionen", "More actions"));
        moreBtn.Click += (_, _) =>
        {
            menu.PlacementTarget = moreBtn;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        };
        Grid.SetColumn(moreBtn, 6);
        grid.Children.Add(moreBtn);

        var card = new Border
        {
            Background = (Brush)FindResource("PanelBrush"),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 3, 0, 3),
            Cursor = Cursors.Hand,
            ContextMenu = menu,
            Child = grid
        };
        card.MouseLeftButtonUp += (_, e) =>
        {
            // A click on a control inside the row (button, the note box) is not a click on the row.
            // Events from the context menu bubble here through the logical tree even though its
            // popup is not part of the row's visuals — those are not row clicks either.
            if (e.OriginalSource is not DependencyObject source) return;
            for (DependencyObject? d = source; d != null; d = ParentOf(d))
            {
                if (d == card) { OpenPreview(it); return; }
                if (d is System.Windows.Controls.Primitives.ButtonBase or System.Windows.Controls.Primitives.TextBoxBase) return;
            }
        };
        return new MediaRow(it, card, thumbnail, badge, details);
    }

    /// <summary>The per-row "…" menu.</summary>
    private ContextMenu BuildRowMenu(MediaEntry it, RowNoteTitle title)
    {
        var menu = new ContextMenu();

        var editNote = new MenuItem { Header = L.T("Notiz bearbeiten", "Edit note") };
        editNote.Click += (_, _) => title.BeginEdit();
        menu.Items.Add(editNote);

        var showInFolder = new MenuItem { Header = L.T("Im Ordner zeigen", "Show in folder") };
        showInFolder.Click += (_, _) => ShowInExplorer(it.FilePath);
        menu.Items.Add(showInFolder);

        var external = new MenuItem { Header = L.T("Extern öffnen", "Open externally") };
        external.Click += (_, _) => MediaPreviewWindow.OpenExternal(it.FilePath);
        menu.Items.Add(external);

        // Trim: the clip editor (MP4 / MOV videos only; its index reader does not know other containers)
        var trim = new MenuItem { Header = L.T("Schneiden…", "Trim…") };
        ToolTipService.SetShowOnDisabled(trim, true);
        bool trimmable = it.IsTrimmable;
        trim.IsEnabled = trimmable;
        trim.ToolTip = trimmable ? null : L.T("Nur MP4- und MOV-Videos lassen sich schneiden.", "Only MP4 and MOV videos can be trimmed.");
        trim.Click += (_, _) =>
        {
            if (App.Host is { } host) ClipEditorWindow.Open(host, it.FilePath);
        };
        menu.Items.Add(trim);

        // Discord: re-encode to fit an upload limit. The sizes come from the settings and are read when the
        // menu opens, so a changed setting shows up without rebuilding the rows.
        menu.Items.Add(new Separator());
        var small = new MenuItem();
        var large = new MenuItem();
        ToolTipService.SetShowOnDisabled(small, true);
        ToolTipService.SetShowOnDisabled(large, true);
        small.Click += (_, _) => StartDiscordCompress(it, small: true);
        large.Click += (_, _) => StartDiscordCompress(it, small: false);
        menu.Items.Add(small);
        menu.Items.Add(large);

        void RefreshDiscordItems()
        {
            var (smallTarget, largeTarget) = DiscordCompressRules.Targets(App.Host?.Settings.Current.Discord ?? new Models.DiscordCompressSettings());
            small.Header = "Discord " + DiscordCompressRules.TargetLabel(smallTarget);
            large.Header = "Discord " + DiscordCompressRules.TargetLabel(largeTarget);

            bool video = it.Kind is not (MediaKind.Gif or MediaKind.Screenshot);
            bool busy = App.Host?.Discord.Snapshot(it.FilePath) is { Active: true };
            small.IsEnabled = large.IsEnabled = video && !busy;
            small.ToolTip = large.ToolTip = !video
                ? L.T("GIFs und Screenshots lassen sich nicht komprimieren.", "GIFs and screenshots cannot be compressed.")
                : busy ? L.T("Dieser Clip wird gerade komprimiert.", "This clip is being compressed.")
                       : L.T("Auf dieses Limit komprimieren und in die Zwischenablage legen (Strg+V in Discord).",
                             "Compress to this limit and copy the result to the clipboard (Ctrl+V in Discord).");
        }
        RefreshDiscordItems();

        // Delete: always into the Recycle Bin, which is the undo, so there is no question first. The note and star stay
        // in the store, so a file restored from the bin gets them back.
        menu.Items.Add(new Separator());
        var delete = new MenuItem { Header = L.T("Löschen", "Delete") };
        delete.SetResourceReference(MenuItem.ForegroundProperty, "DangerBrush");
        ToolTipService.SetShowOnDisabled(delete, true);
        delete.Click += (_, _) => DeleteToRecycleBin(it);
        menu.Items.Add(delete);

        // Read when the menu opens only: the file and drive checks would cost every row of every reload (more so on a share).
        void RefreshDeleteItem()
        {
            var host = App.Host;
            var state = GalleryDeleteRules.ItemState(
                fileExists: File.Exists(it.FilePath),
                recyclable: RecycleBin.IsSupportedPath(it.FilePath),
                compressing: host?.Discord.Snapshot(it.FilePath) is { Active: true },
                deleting: host?.GalleryDelete.IsDeleting(it.FilePath) == true);
            delete.IsEnabled = state.Enabled && host is not null;
            delete.ToolTip = state.ToolTip;
        }

        menu.Opened += (_, _) =>
        {
            RefreshDiscordItems();
            RefreshDeleteItem();
        };

        return menu;
    }

    /// <summary>
    /// The gallery's window owns Windows' "delete permanently?" (if it asks): the board's widgets are topmost and would
    /// cover a question without an owner. Toast and reload come from the service.
    /// </summary>
    private void DeleteToRecycleBin(MediaEntry it)
    {
        if (App.Host is not { } host) return;
        var owner = Window.GetWindow(this) is { } window ? new System.Windows.Interop.WindowInteropHelper(window).Handle : IntPtr.Zero;
        _ = host.GalleryDelete.DeleteAsync(it.FilePath, owner);
    }

    private void StartDiscordCompress(MediaEntry it, bool small)
    {
        var host = App.Host;
        if (host is null) return;
        var (smallTarget, largeTarget) = DiscordCompressRules.Targets(host.Settings.Current.Discord);
        host.Discord.Start(it.FilePath, small ? smallTarget : largeTarget);   // the row follows the job through JobChanged
    }

    private void OnCompressJobChanged(CompressJobSnapshot snapshot)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_compressLines.TryGetValue(snapshot.SourcePath, out var line)) line.Apply(snapshot);
            // A finished compress is a new file in the "Komprimiert" folder.
            if (snapshot.Outcome == CompressStatus.Succeeded) OnFilesChanged();
        }));
    }

    /// <summary>A small icon-only button in the row's muted look.</summary>
    private System.Windows.Controls.Button IconButton(string glyph, string tooltip)
    {
        var icon = IconGlyph.Make(glyph, 14);
        icon.Foreground = (Brush)FindResource("MutedBrush");
        return new System.Windows.Controls.Button
        {
            Content = icon,
            Background = Brushes.Transparent,
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 0, 2, 0),
            ToolTip = tooltip
        };
    }

    /// <summary>Visual parent where there is one, else the logical one (text runs, popup roots).</summary>
    private static DependencyObject? ParentOf(DependencyObject d)
    {
        if (d is Visual or System.Windows.Media.Media3D.Visual3D) return VisualTreeHelper.GetParent(d);
        return d is ContentElement ce ? ContentOperations.GetParent(ce) : LogicalTreeHelper.GetParent(d);
    }

    private void OpenPreview(MediaEntry entry)
    {
        if (App.Host is not { } host || _sharedPreviews is not { } previews) return;
        MediaPreviewWindow.Open(Window.GetWindow(this), host, entry, previews);
    }

    private static void ShowInExplorer(string path)
    {
        if (!File.Exists(path))
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                try { Process.Start("explorer.exe", dir); } catch { }
            return;
        }
        try { Process.Start("explorer.exe", "/select,\"" + path + "\""); }
        catch (Exception ex) { Logger.Error("ShowInExplorer failed: " + path, ex); }
    }

    private static void OpenFolder(string dir)
    {
        try { Directory.CreateDirectory(dir); } catch { }
        try { Process.Start("explorer.exe", dir); } catch { }
    }

    internal static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }

}
