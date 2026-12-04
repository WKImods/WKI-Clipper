using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using WKI_Clipper.Models;
using WKI_Clipper.Services.AutoClicker;

namespace WKI_Clipper.Services;

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        // Safety net: a stray NaN/Infinity in ANY double (window geometry, sliders)
        // would otherwise make the whole settings file unwritable and brick startup.
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>Current settings schema version — bump when migrating.</summary>
    public const int CurrentSchemaVersion = 13;

    public string SettingsFilePath { get; }
    /// <summary>Previous version of settings.json, kept by every Save (see <see cref="Save"/>).</summary>
    public string BackupFilePath { get; }
    private string TempFilePath => SettingsFilePath + ".tmp";
    public string AppDataDir { get; }
    public bool IsFirstRun { get; private set; }
    public string? PersistenceError { get; private set; }
    public event EventHandler? PersistenceStatusChanged;

    public AppSettings Current { get; private set; } = new();

    public event EventHandler<AppSettings>? SettingsChanged;

    // Save runs from the UI thread, hotkeys and widget callbacks; two writers on one temp file
    // would corrupt exactly what the temp file is there to protect.
    private readonly object _saveLock = new();

    public SettingsService()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WKI_Clipper"))
    {
    }

    // Test seam: lets tests run against a throwaway directory instead of the real AppData.
    internal SettingsService(string appDataDir)
    {
        AppDataDir = appDataDir;
        Directory.CreateDirectory(AppDataDir);
        SettingsFilePath = Path.Combine(AppDataDir, "settings.json");
        BackupFilePath = SettingsFilePath + ".bak";
    }

    public AppSettings Load() => Load(createOutputDirectories: true);

    internal AppSettings Load(bool createOutputDirectories)
    {
        bool mainExists = File.Exists(SettingsFilePath);
        IsFirstRun = !mainExists && !File.Exists(BackupFilePath);
        var loaded = TryRead(SettingsFilePath);

        if (loaded == null)
        {
            // A truncated or missing settings.json is what an interrupted write used to leave
            // behind; the previous version is one Save away.
            var fromBackup = TryRead(BackupFilePath);

            if (mainExists)
            {
                // Move the broken file aside BEFORE any Save: Save rotates settings.json into
                // the .bak, and that must never be the broken copy.
                var broken = SettingsFilePath + ".broken-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                try { File.Move(SettingsFilePath, broken); } catch { }
            }

            if (fromBackup != null)
            {
                Logger.Warn(mainExists
                    ? "Settings: settings.json is unreadable — restored the previous version from settings.json.bak"
                    : "Settings: settings.json is missing — restored the previous version from settings.json.bak");
                Current = fromBackup;
                EnsureSections(Current);
                Save();
            }
            else
            {
                // Fresh install (nothing on disk), or corrupt with no usable backup: modern
                // defaults (Auto capture + coupled audio), no legacy migration needed.
                if (mainExists) Logger.Warn("Settings: settings.json is unreadable and there is no usable backup — starting with defaults");
                Current = new AppSettings { SchemaVersion = CurrentSchemaVersion };
                Save();
            }
        }
        else
        {
            Current = loaded;
        }

        EnsureSections(Current);
        if (MigrateIfNeeded(Current))
            Save();

        if (createOutputDirectories) EnsureOutputDirs();
        return Current;
    }

    /// <summary>
    /// A missing section keeps its initializer, but an explicit <c>null</c> in the file replaces it.
    /// Sections added without a schema bump are guarded here so a hand-edited file cannot null them out.
    /// </summary>
    internal static void EnsureSections(AppSettings s)
    {
        SettingsNormalization.Ensure(s);
        s.Sounds ??= new SoundSettings();
        s.Sounds.CustomFiles ??= new();
        s.Discord ??= new DiscordCompressSettings();
        s.Gamepad ??= new GamepadSettings();
        s.Gamepad.Bindings ??= new();
        s.Shortcuts ??= new ShortcutSettings();
        s.Shortcuts.Items ??= new();
        s.Shortcuts.RecentGames ??= new();
        s.Theme ??= new ThemeSettings();
        s.AutoClicker ??= new AutoClickerSettings();
        // Hand-edited blacklists: null entries, doubled or path-form exes are cleaned up like the profile keys below.
        s.AutoClicker.Blacklist = AutoClickerBlacklist.Normalize(s.AutoClicker.Blacklist);
        if (string.IsNullOrWhiteSpace(s.AutoClicker.GamingUtilitiesTab)) s.AutoClicker.GamingUtilitiesTab = "Crosshair";
        // The native clicker: a hand-edited file may carry out-of-range numbers, null lists or a broken hotkey.
        s.AutoClicker.Clicker ??= new ClickerSettings();
        ClickerSettingsRules.Normalize(s.AutoClicker.Clicker);
        // Per-game profiles: keys of a hand-edited file may differ in case/path form from the ones the lookup uses.
        s.GameProfiles = GameProfiles.Normalize(s.GameProfiles);
    }

    /// <summary>Parsed settings, or null when the file is missing, empty or not valid settings JSON.</summary>
    private static AppSettings? TryRead(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Removes settings.json together with its .bak and .tmp. Deleting only settings.json would
    /// not reset anything: the next Load would restore the backup.
    /// </summary>
    public void DeleteSettingsFiles()
    {
        lock (_saveLock)
        {
            foreach (var path in new[] { SettingsFilePath, BackupFilePath, TempFilePath })
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }
    }

    /// <summary>
    /// Upgrades an older settings file in place. Returns true if anything changed
    /// (so the caller re-saves). Migration is best-effort — it derives the new
    /// <see cref="CaptureProfile"/> from the legacy video CaptureSource + GameOnly
    /// audio fields so existing users keep a sensible behaviour.
    /// </summary>
    internal static bool MigrateIfNeeded(AppSettings s)
    {
        if (s.SchemaVersion >= CurrentSchemaVersion) return false;
        bool changed = false;

        // v0 → v1: legacy Video.CaptureSource + Audio.SystemCaptureMode/GameProcessName
        // become a unified CaptureProfile.
        if (s.SchemaVersion < 1)
        {
            if (s.Audio.SystemCaptureMode == AudioCaptureMode.GameOnly)
            {
                s.Capture.CoupleAudio = true;
                if (!string.IsNullOrEmpty(s.Audio.GameProcessName))
                {
                    s.Capture.Mode = CaptureMode.Window;
                    s.Capture.TargetProcessName = s.Audio.GameProcessName;
                }
                else
                {
                    s.Capture.Mode = CaptureMode.Auto;
                }
            }
            else
            {
                s.Capture.CoupleAudio = false;
                s.Capture.Mode = s.Video.CaptureSource == Models.CaptureSource.ActiveWindow
                    ? CaptureMode.Auto
                    : CaptureMode.Monitor;
            }
            s.SchemaVersion = 1;
            changed = true;
            Logger.Info($"Settings migrated to schema v1: Capture.Mode={s.Capture.Mode}, CoupleAudio={s.Capture.CoupleAudio}, TargetProcess='{s.Capture.TargetProcessName ?? "(null)"}'");
        }

        // v1 → v2: widget-overlay layout. Ensure the five built-in widgets exist so
        // the host has a layout to place; just re-stamp the version otherwise.
        if (s.SchemaVersion < 2)
        {
            if (s.Widgets == null || s.Widgets.Widgets == null || s.Widgets.Widgets.Count == 0)
                s.Widgets = new WidgetSettings();
            s.SchemaVersion = 2;
            changed = true;
            Logger.Info($"Settings migrated to schema v2: {s.Widgets.Widgets.Count} widgets in layout");
        }

        // v2 → v3: crosshair overlay. Existing files carry a saved Hotkeys dictionary,
        // so newly added default bindings (Ctrl+Alt+C) would never reach them — merge
        // in any missing defaults. Same for the new crosshair widget in the layout.
        if (s.SchemaVersion < 3)
        {
            foreach (var kv in new AppSettings().Hotkeys)
            {
                if (!s.Hotkeys.ContainsKey(kv.Key))
                {
                    s.Hotkeys[kv.Key] = kv.Value;
                    Logger.Info($"Migration v3: added missing default hotkey '{kv.Key}'");
                }
            }
            s.Widgets.GetOrAdd(WidgetId.Crosshair);
            s.SchemaVersion = 3;
            changed = true;
            Logger.Info("Settings migrated to schema v3: crosshair hotkey + widget ensured");
        }

        // v3 → v4: instant-GIF hotkey (F8). Merge any still-missing default bindings
        // into an existing file so the new SaveGif hotkey reaches current users.
        if (s.SchemaVersion < 4)
        {
            foreach (var kv in new AppSettings().Hotkeys)
            {
                if (!s.Hotkeys.ContainsKey(kv.Key))
                {
                    s.Hotkeys[kv.Key] = kv.Value;
                    Logger.Info($"Migration v4: added missing default hotkey '{kv.Key}'");
                }
            }
            s.SchemaVersion = 4;
            changed = true;
            Logger.Info("Settings migrated to schema v4: GIF hotkey ensured");
        }

        // v4 → v5: Streaming widget (software stream deck for OBS). Ensure the
        // section exists with an empty grid and the widget appears in the layout.
        if (s.SchemaVersion < 5)
        {
            s.Streaming ??= new StreamingSettings();
            s.Widgets.GetOrAdd(WidgetId.Streaming);
            s.SchemaVersion = 5;
            changed = true;
            Logger.Info("Settings migrated to schema v5: streaming section + widget ensured");
        }

        // v5 → v6: OBS mixer + go-live preflight widgets.
        if (s.SchemaVersion < 6)
        {
            s.Streaming.Preflight ??= new PreflightSettings();
            s.Widgets.GetOrAdd(WidgetId.Mixer);
            s.Widgets.GetOrAdd(WidgetId.Preflight);
            s.SchemaVersion = 6;
            changed = true;
            Logger.Info("Settings migrated to schema v6: mixer + preflight widgets ensured");
        }

        // v6 → v7: Twitch chat + music player widgets.
        if (s.SchemaVersion < 7)
        {
            s.Chat ??= new ChatSettings();
            s.Music ??= new MusicSettings();
            // Chat is click-through by default so a pinned overlay can't swallow clicks.
            s.Widgets.GetOrAdd(WidgetId.Chat).ClickThrough = true;
            s.Widgets.GetOrAdd(WidgetId.Music);
            s.SchemaVersion = 7;
            changed = true;
            Logger.Info("Settings migrated to schema v7: chat + music widgets ensured");
        }

        // v7 → v8: OBS scenes & sources widget.
        if (s.SchemaVersion < 8)
        {
            s.Widgets.GetOrAdd(WidgetId.Sources);
            s.SchemaVersion = 8;
            changed = true;
            Logger.Info("Settings migrated to schema v8: sources widget ensured");
        }

        // v8 → v9: Spotify + WhatsApp widgets and the (unbound) Spotify hotkeys.
        if (s.SchemaVersion < 9)
        {
            s.Spotify ??= new SpotifySettings();
            s.WhatsApp ??= new WhatsAppSettings();
            foreach (var kv in new AppSettings().Hotkeys)
                s.Hotkeys.TryAdd(kv.Key, kv.Value);
            s.Widgets.GetOrAdd(WidgetId.Spotify);
            // GetOrAdd takes the defaults for a missing entry, so WhatsApp arrives
            // capture-excluded and click-through.
            s.Widgets.GetOrAdd(WidgetId.WhatsApp);
            s.SchemaVersion = 9;
            changed = true;
            Logger.Info("Settings migrated to schema v9: Spotify + WhatsApp widgets ensured");
        }

        // v9 → v10: shortcut bar. The section arrives with its defaults (expanded, no items yet:
        // the first scan fills the launchers); only the version is stamped.
        if (s.SchemaVersion < 10)
        {
            s.Shortcuts ??= new ShortcutSettings();
            s.SchemaVersion = 10;
            changed = true;
            Logger.Info("Settings migrated to schema v10: shortcut bar section ensured");
        }

        // v10 → v11: Gaming Utilities widget (crosshair + AutoClicker tabs). The section arrives with its defaults (empty
        // blacklist, warning not yet acknowledged, crosshair tab); only the version is stamped.
        if (s.SchemaVersion < 11)
        {
            s.AutoClicker ??= new AutoClickerSettings();
            s.SchemaVersion = 11;
            changed = true;
            Logger.Info("Settings migrated to schema v11: Gaming Utilities / AutoClicker section ensured");
        }

        // v11 → v12: the native clicker. The Clicker sub-section arrives with its defaults (Ctrl+Alt+Y, 25 per second, not armed);
        // "Clicker bereit" is always off after an upgrade so the helper process never starts without the user's say-so.
        if (s.SchemaVersion < 12)
        {
            s.AutoClicker ??= new AutoClickerSettings();
            s.AutoClicker.Clicker ??= new ClickerSettings();
            s.AutoClicker.Clicker.Armed = false;
            s.SchemaVersion = 12;
            changed = true;
            Logger.Info("Settings migrated to schema v12: native AutoClicker section ensured (not armed)");
        }

        if (s.SchemaVersion < 13)
        {
            // The old shipped channel was not evidence that the user opted into networking.
            if (string.Equals(s.Chat.Channel?.Trim(), "oskar_blitz", StringComparison.OrdinalIgnoreCase))
                s.Chat.AutoConnect = false;
            s.SchemaVersion = 13;
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// Writes settings.json atomically: the new content goes to settings.json.tmp first and is
    /// then swapped in with File.Replace, which also keeps the previous version as
    /// settings.json.bak. Saving straight into settings.json (once per slider move) meant any
    /// interrupted write left a truncated file and Load() reset every setting to default.
    /// </summary>
    public void Save()
    {
        var oldError = PersistenceError;
        // A failed save must never take the app down (it is called from startup,
        // hotkeys and every settings widget). Log it and keep running with the
        // in-memory settings instead.
        try
        {
            lock (_saveLock)
            {
                var json = JsonSerializer.Serialize(Current, JsonOptions);
                File.WriteAllText(TempFilePath, json);
                if (File.Exists(SettingsFilePath))
                    // ignoreMetadataErrors: merging ACLs/attributes from the old file can fail on some
                    // volumes (synced or redirected AppData) and must not turn into a lost save.
                    File.Replace(TempFilePath, SettingsFilePath, BackupFilePath, ignoreMetadataErrors: true);
                else
                    File.Move(TempFilePath, SettingsFilePath);
                PersistenceError = null;
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Settings save failed — continuing with in-memory settings", ex);
            PersistenceError = ex.Message;
        }
        if (oldError != PersistenceError) PersistenceStatusChanged?.Invoke(this, EventArgs.Empty);
        SettingsChanged?.Invoke(this, Current);
    }

    public void Update(Action<AppSettings> mutator)
    {
        mutator(Current);
        Save();
    }

    private void EnsureOutputDirs()
    {
        var o = Current.Output;
        TryCreate(ExpandPath(o.ClipsFolder));
        TryCreate(ExpandPath(o.ScreenshotsFolder));
        // The folder the buffer will really use (a configured "D:" or relative path falls back to the default there).
        TryCreate(ExpandPath(PathRules.SafeBufferFolder(o.BufferFolder, o.ClipsFolder, o.ScreenshotsFolder,
            PathRules.DefaultBufferFolder, PathRules.InstallDirectory)));
    }

    /// <summary>
    /// Environment variables expanded AND resolved to a full path. Every program has its own "current directory", and
    /// ffmpeg (started in its own folder) disagrees with the clipper about where a relative path or a bare "D:" points.
    /// Resolving once, here, hands the same answer to both. An empty or malformed path comes back unchanged.
    /// </summary>
    public static string ExpandPath(string path)
    {
        var expanded = Environment.ExpandEnvironmentVariables(path);
        try { return Path.GetFullPath(expanded); }
        catch (Exception) { return expanded; }
    }

    private static void TryCreate(string dir)
    {
        try { Directory.CreateDirectory(dir); } catch { /* ignore */ }
    }
}
