using System.Collections.Generic;
using System.ComponentModel;
using System.Text.Json.Serialization;

namespace WKI_Clipper.Models;

public sealed class AppSettings
{
    /// <summary>
    /// Bumped when the settings shape changes so <see cref="Services.SettingsService"/>
    /// can migrate old files. 0 = pre-CaptureProfile (legacy CaptureSource + GameProcessName).
    /// </summary>
    public int SchemaVersion { get; set; }

    public AudioSettings Audio { get; set; } = new();
    public VideoSettings Video { get; set; } = new();
    public CaptureProfile Capture { get; set; } = new();
    public ReplayBufferSettings ReplayBuffer { get; set; } = new();
    public OutputSettings Output { get; set; } = new();
    public Dictionary<string, HotkeyBinding> Hotkeys { get; set; } = HotkeyDefaults();
    public BehaviorSettings Behavior { get; set; } = new();
    public WidgetSettings Widgets { get; set; } = new();
    public CrosshairSettings Crosshair { get; set; } = new();
    public GifSettings Gif { get; set; } = new();
    public StreamingSettings Streaming { get; set; } = new();
    public ChatSettings Chat { get; set; } = new();
    public MusicSettings Music { get; set; } = new();
    public SpotifySettings Spotify { get; set; } = new();
    public WhatsAppSettings WhatsApp { get; set; } = new();
    public PerfOverlaySettings PerfOverlay { get; set; } = new();
    public SoundSettings Sounds { get; set; } = new();
    public DiscordCompressSettings Discord { get; set; } = new();
    public GamepadSettings Gamepad { get; set; } = new();
    public ShortcutSettings Shortcuts { get; set; } = new();
    public ThemeSettings Theme { get; set; } = new();
    public AutoClickerSettings AutoClicker { get; set; } = new();

    /// <summary>
    /// Per-game overrides (F9 length, crosshair look), keyed by the lower-case exe file name. Keys are cleaned up
    /// on load (<see cref="Services.GameProfiles.Normalize"/>); a game without an entry uses the standard settings.
    /// </summary>
    public Dictionary<string, GameProfile> GameProfiles { get; set; } = new();

    internal static Dictionary<string, HotkeyBinding> HotkeyDefaults() => new()
    {
        // Spotify control is opt-in: Key = 0 means "not bound" (bind in the hotkey tab).
        [HotkeyActions.SpotifyPlayPause] = new HotkeyBinding(),
        [HotkeyActions.SpotifyNext]      = new HotkeyBinding(),
        [HotkeyActions.SpotifyPrevious]  = new HotkeyBinding(),
        [HotkeyActions.TogglePerfOverlay] = new HotkeyBinding(),
        [HotkeyActions.SaveReplayShort] = new HotkeyBinding(),
        [HotkeyActions.SaveReplayMedium] = new HotkeyBinding(),
        [HotkeyActions.SaveReplayLong] = new HotkeyBinding(),
        [HotkeyActions.SaveReplay]      = new HotkeyBinding { Modifiers = 0,                                Key = 0x78 }, // F9
        [HotkeyActions.Screenshot]      = new HotkeyBinding { Modifiers = 0,                                Key = 0x79 }, // F10
        [HotkeyActions.ToggleRecording] = new HotkeyBinding { Modifiers = HotkeyModifier.Control,           Key = 0x78 }, // Ctrl+F9
        [HotkeyActions.ToggleOverlay]   = new HotkeyBinding { Modifiers = HotkeyModifier.Control | HotkeyModifier.Alt, Key = 0x47 }, // Ctrl+Alt+G (Ctrl+Shift+G kollidiert mit Discord)
        [HotkeyActions.ToggleBuffer]    = new HotkeyBinding { Modifiers = HotkeyModifier.Control,           Key = 0x79 }, // Ctrl+F10
        [HotkeyActions.ToggleCrosshair] = new HotkeyBinding { Modifiers = HotkeyModifier.Control | HotkeyModifier.Alt, Key = 0x43 }, // Ctrl+Alt+C
        [HotkeyActions.SaveGif]         = new HotkeyBinding { Modifiers = 0,                                Key = 0x77 }  // F8
    };
}

public static class HotkeyActions
{
    public const string SaveReplay = "SaveReplay";
    public const string SaveReplayShort = "SaveReplayShort";
    public const string SaveReplayMedium = "SaveReplayMedium";
    public const string SaveReplayLong = "SaveReplayLong";
    public const string Screenshot = "Screenshot";
    public const string ToggleRecording = "ToggleRecording";
    public const string ToggleOverlay = "ToggleOverlay";
    public const string ToggleBuffer = "ToggleBuffer";
    public const string ToggleCrosshair = "ToggleCrosshair";
    public const string SaveGif = "SaveGif";
    public const string SpotifyPlayPause = "SpotifyPlayPause";
    public const string SpotifyNext = "SpotifyNext";
    public const string SpotifyPrevious = "SpotifyPrevious";
    /// <summary>Show/hide the on-screen performance overlay (unbound by default).</summary>
    public const string TogglePerfOverlay = "TogglePerfOverlay";
}

public sealed class AudioSettings
{
    public bool RecordMicrophone { get; set; } = true;
    public bool RecordSystemSound { get; set; } = true;
    public string MicDeviceId { get; set; } = "default";
    public string SystemDeviceId { get; set; } = "default";
    /// <summary>1.0 = neutral. 2.0 = +6 dB (lauter). 0.5 = -6 dB (leiser).</summary>
    public double MicVolume { get; set; } = 2.0;
    public double SystemVolume { get; set; } = 1.0;
    /// <summary>
    /// Compensates WASAPI capture latency. Negative = audio shifted EARLIER
    /// (typical fix when audio plays delayed vs video). Range roughly -500..+500 ms.
    /// </summary>
    public int OffsetMilliseconds { get; set; } = 0;

    /// <summary>
    /// AllAudio = standard loopback (everything). GameOnly = only the selected process.
    /// </summary>
    public AudioCaptureMode SystemCaptureMode { get; set; } = AudioCaptureMode.AllAudio;

    /// <summary>
    /// Process name (without .exe) for GameOnly mode. null = auto-detect foreground window.
    /// </summary>
    public string? GameProcessName { get; set; }

    /// <summary>
    /// When true AND both mic and system audio are captured, the microphone is written
    /// to its OWN second audio track (track 1 = system, track 2 = mic) instead of being
    /// mixed in — so it can be edited separately. No effect if only one source is on.
    /// </summary>
    public bool SeparateMicTrack { get; set; } = false;
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AudioCaptureMode
{
    /// <summary>Standard WASAPI Loopback — captures ALL system audio.</summary>
    AllAudio,
    /// <summary>Process Loopback — captures ONLY audio from a specific process tree.</summary>
    GameOnly
}

/// <summary>
/// The single source of truth for "what gets clipped" — consumed identically by
/// the replay buffer, manual recording, screenshots and (when coupled) audio.
/// </summary>
public sealed class CaptureProfile
{
    /// <summary>How the video target is chosen.</summary>
    public CaptureMode Mode { get; set; } = CaptureMode.Auto;

    /// <summary>
    /// For <see cref="CaptureMode.Monitor"/>: the GDI name (<c>\\.\DISPLAYn</c>) of the chosen
    /// monitor. It is a source slot of the graphics adapter, NOT a property of the monitor:
    /// it can change after replugging, waking up or a driver reset. Only a legacy value
    /// (0.19 and older stored nothing else) and the tie-breaker between identical models;
    /// the identity is <see cref="MonitorDevicePath"/>. All Monitor* fields null = primary monitor.
    /// </summary>
    public string? MonitorDeviceName { get; set; }

    /// <summary>
    /// For <see cref="CaptureMode.Monitor"/>: the monitor device path of the chosen monitor
    /// (CCD <c>monitorDevicePath</c>, compared case-insensitively) - its stable identity.
    /// </summary>
    public string? MonitorDevicePath { get; set; }

    /// <summary>The Windows name of the chosen monitor ("LG ULTRAGEAR+"), to label it while it is not connected.</summary>
    public string? MonitorFriendlyName { get; set; }

    /// <summary>EDID manufacturer id of the chosen monitor: finds it again when its device path changed.</summary>
    public ushort? MonitorEdidMfg { get; set; }

    /// <summary>EDID product code of the chosen monitor (see <see cref="MonitorEdidMfg"/>).</summary>
    public ushort? MonitorEdidProduct { get; set; }

    /// <summary>
    /// For <see cref="CaptureMode.Window"/>: the process name (without .exe) whose
    /// window's monitor is captured and whose audio is used when coupled.
    /// </summary>
    public string? TargetProcessName { get; set; }

    /// <summary>
    /// When true, the audio route follows the resolved video target's process
    /// (capture only the game's sound). When false, audio uses the Audio-tab
    /// settings (all sounds / manual GameOnly).
    /// </summary>
    public bool CoupleAudio { get; set; } = true;
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CaptureMode
{
    /// <summary>Capture the monitor of the current foreground app, pinned. Audio follows that app.</summary>
    Auto,
    /// <summary>Capture the monitor of a specific chosen window/process, pinned.</summary>
    Window,
    /// <summary>Capture a whole chosen monitor (e.g. for tutorials).</summary>
    Monitor
}

/// <summary>Runtime decision for the system-audio source of a capture session.</summary>
public enum SystemAudioMode
{
    /// <summary>No system audio (mic-only or nothing).</summary>
    None,
    /// <summary>WASAPI loopback of the whole render device.</summary>
    AllAudio,
    /// <summary>Process loopback of a specific PID tree.</summary>
    Process
}

/// <summary>Which sources an audio pipe may open — used to split mic and system onto separate tracks.</summary>
public enum AudioSourceMask
{
    /// <summary>Mic + system, mixed into one stream (default single-track behaviour).</summary>
    Both,
    /// <summary>System audio only (track 1 of a separate-mic recording).</summary>
    SystemOnly,
    /// <summary>Microphone only (track 2 of a separate-mic recording).</summary>
    MicOnly
}

public sealed class VideoSettings
{
    public ResolutionPreset Resolution { get; set; } = ResolutionPreset.Native;
    public int Framerate { get; set; } = 60;
    public string Codec { get; set; } = "h264_amf";
    public QualityPreset Quality { get; set; } = QualityPreset.Mittel;
    public int Bitrate { get; set; } = 25_000_000;   // used when Quality == Custom
    public CaptureSource CaptureSource { get; set; } = CaptureSource.Display;

    /// <summary>
    /// Use AMF's own screen capture (vsrc_amf) instead of ddagrab. Much cheaper — it keeps
    /// frames on the GPU — but OFF by default, because it is driver-level and has twice
    /// shown side effects the app cannot control: it ignores WDA_EXCLUDEFROMCAPTURE (the
    /// crosshair lands in every clip) and it is suspected of leaving the display pipeline
    /// in a degraded state that outlives the process, which would explain a system-wide
    /// stutter persisting until reboot. Opt in only while actually verifying it.
    /// </summary>
    public bool UseAmfCapture { get; set; } = false;
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CaptureSource
{
    /// <summary>Capture the whole desktop via ddagrab (DXGI Desktop Duplication).</summary>
    Display,
    /// <summary>Capture the foreground window at recording start via gdigrab title=.</summary>
    ActiveWindow
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ResolutionPreset { FullHD, WQHD, UHD, Native }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum QualityPreset { Niedrig, Mittel, Hoch, SehrHoch, Custom }

public static class QualityPresets
{
    /// <summary>Returns bitrate in bps for a (quality, resolution) combination.</summary>
    public static int ComputeBitrate(QualityPreset q, ResolutionPreset r)
    {
        // Effective tier: Native is treated like WQHD until we wire monitor detection through.
        var tier = r switch
        {
            ResolutionPreset.FullHD => 0,
            ResolutionPreset.WQHD   => 1,
            ResolutionPreset.UHD    => 2,
            ResolutionPreset.Native => 1,
            _                       => 1
        };

        // Rows = quality (Niedrig..SehrHoch), Cols = tier (FHD/QHD/UHD)
        // Mbps × 1e6
        int[,] mbps =
        {
            {  8, 14, 25 },  // Niedrig
            { 15, 25, 45 },  // Mittel (default)
            { 25, 40, 80 },  // Hoch
            { 40, 70, 150 }, // Sehr hoch
        };

        int qi = q switch
        {
            QualityPreset.Niedrig => 0,
            QualityPreset.Mittel  => 1,
            QualityPreset.Hoch    => 2,
            QualityPreset.SehrHoch => 3,
            _ => 1
        };

        return mbps[qi, tier] * 1_000_000;
    }
}

public sealed class ReplayBufferSettings
{
    public bool Enabled { get; set; } = true;
    public int DurationSeconds { get; set; } = 60;
    public int SegmentDurationSeconds { get; set; } = 5;

    /// <summary>
    /// Hidden (settings.json only). False = old behaviour: only the newest uninterrupted run is saved,
    /// instead of stitching the runs before and after a gap (Alt-Tab, Ctrl+F9 recording) into one clip.
    /// </summary>
    public bool StitchAcrossGaps { get; set; } = true;

    /// <summary>Hidden (settings.json only). Null = <c>KeyframePolicy.Default</c>.</summary>
    public WKI_Clipper.Services.KeyframeMode? KeyframeModeOverride { get; set; }

    /// <summary>
    /// Where the ring lives. Auto = in RAM when the lookback fits <see cref="MaxMemoryMB"/> (about five minutes at the
    /// usual bitrates: no files, no SSD wear), otherwise the hidden seg_*.mp4 ring in the buffer folder.
    /// </summary>
    public WKI_Clipper.Services.BufferStorageMode StorageMode { get; set; } = WKI_Clipper.Services.BufferStorageMode.Auto;

    /// <summary>
    /// RAM budget of the in-memory ring in MB (settings.json only). 0 = automatic: min(2048, 15 % of the physical RAM).
    /// Other values are clamped to 256..16384.
    /// </summary>
    public int MaxMemoryMB { get; set; }

    /// <summary>Maximum owned disk-cache footprint in MiB, independent of free-space reserve.</summary>
    public int MaxDiskMB { get; set; } = 8192;

    /// <summary>Free space to preserve on the buffer volume in MiB.</summary>
    public int MinimumFreeDiskMB { get; set; } = 5120;

    /// <summary>Per-action save lengths; these never influence the ring's capacity.</summary>
    public Dictionary<string, int> ClipActionSeconds { get; set; } = new()
    {
        [HotkeyActions.SaveReplayShort] = 30,
        [HotkeyActions.SaveReplayMedium] = 60,
        [HotkeyActions.SaveReplayLong] = 300
    };
}

public sealed class OutputSettings
{
    public string ClipsFolder { get; set; } = @"%USERPROFILE%\Videos\WKI_Clipper\Clips";
    public string ScreenshotsFolder { get; set; } = @"%USERPROFILE%\Videos\WKI_Clipper\Screenshots";
    public string BufferFolder { get; set; } = @"%LOCALAPPDATA%\WKI_Clipper\buffer";
    public string FilenameTemplate { get; set; } = "Clip_{date}_{time}";
    /// <summary>
    /// File clips, recordings, GIFs and screenshots into one subfolder per game
    /// (Clips\Arma Reforger\…). Existing files stay where they are; the gallery reads both.
    /// </summary>
    public bool SortByGame { get; set; } = true;
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AppLanguage { Deutsch, English }

public sealed class BehaviorSettings
{
    public AppLanguage Language { get; set; } = AppLanguage.Deutsch;
    public bool StartWithWindows { get; set; } = false;
    public bool StartBufferOnLaunch { get; set; } = true;
    /// <summary>
    /// Build all widget windows invisibly shortly after launch, so the FIRST board open
    /// is as fast as every later one (the cost was XAML/JIT + each view's init work).
    /// </summary>
    public bool PrewarmWidgets { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public bool ShowToastNotifications { get; set; } = true;
    public int OverlayAutoCloseSeconds { get; set; } = 10;

    /// <summary>
    /// Show a small "REC" indicator while a manual recording runs. The indicator
    /// window is excluded from screen capture, so it never appears in the recording.
    /// </summary>
    public bool ShowRecordingIndicator { get; set; } = true;
}

/// <summary>
/// The "Streaming" widget: a software stream deck whose buttons drive OBS over
/// obs-websocket v5. Fully self-built — no Elgato software or hardware involved.
/// </summary>
public sealed class StreamingSettings
{
    public ObsConnectionSettings Obs { get; set; } = new();
    public int GridColumns { get; set; } = 4;
    public int GridRows { get; set; } = 3;
    public List<StreamButtonConfig> Buttons { get; set; } = new();
    public PreflightSettings Preflight { get; set; } = new();
}

/// <summary>Read-only Twitch chat overlay (anonymous IRC — no account or key needed).</summary>
public sealed class ChatSettings
{
    /// <summary>Twitch channel to read, without the leading '#'.</summary>
    public string Channel { get; set; } = "";
    public int MaxMessages { get; set; } = 200;
    public double FontSize { get; set; } = 13;
    /// <summary>Connect on app start (the service reconnects on its own if Twitch is down).</summary>
    public bool AutoConnect { get; set; }
    /// <summary>
    /// Toast on raids and gifted subs, so they are not missed while the chat widget is
    /// closed. Deliberately limited to those two — a toast per regular sub or message
    /// would cover the game.
    /// </summary>
    public bool EventToasts { get; set; } = true;
}

/// <summary>
/// Stream music player. The main output feeds the stream (usually a virtual cable);
/// the optional monitor output lets the streamer hear the same track, with its own level.
/// </summary>
public sealed class MusicSettings
{
    public string Folder { get; set; } = "";
    /// <summary>MMDevice id of the stream output (VB-Cable). null = system default.</summary>
    public string? OutputDeviceId { get; set; }
    /// <summary>Second output so you hear the music yourself.</summary>
    public bool MonitorEnabled { get; set; }
    public string? MonitorDeviceId { get; set; }
    /// <summary>Level of what listeners hear (0…1).</summary>
    public float Volume { get; set; } = 0.5f;
    /// <summary>Level of what YOU hear — independent of the stream level.</summary>
    public float MonitorVolume { get; set; } = 0.5f;
    public bool Shuffle { get; set; } = true;
    public bool Repeat { get; set; } = true;
    /// <summary>Text file an OBS text source can read.</summary>
    public string NowPlayingFile { get; set; } = @"%APPDATA%\WKI_Clipper\now_playing.txt";
    public string NowPlayingTemplate { get; set; } = "{artist} - {title}";
}

/// <summary>
/// Spotify widget. The compact view (cover, transport, volume) drives the user's own
/// Spotify app through the Windows media session; the full view is the Spotify web
/// interface. Each view keeps its own window size so switching does not squash one
/// into the other.
/// </summary>
public sealed class SpotifySettings
{
    public bool FullView { get; set; }
    public double CompactWidth { get; set; } = 400;
    public double CompactHeight { get; set; } = 230;
    public double FullWidth { get; set; } = 1000;
    public double FullHeight { get; set; } = 680;
    /// <summary>Page zoom of the web view (Ctrl + mouse wheel).</summary>
    public double Zoom { get; set; } = 1.0;
}

/// <summary>
/// The colour theme: one accent and one glass tint, picked independently. A preset is named by its id; a custom colour ("#RRGGBB")
/// wins over the preset while it is a valid hex. Every field has an initializer, so a settings file written before the section
/// existed simply loads today's theme - no schema migration needed.
/// </summary>
public sealed class ThemeSettings
{
    public string AccentPreset { get; set; } = "wki-orange";
    public string? AccentCustom { get; set; }
    public string GlassPreset { get; set; } = "violet";
    public string? GlassCustom { get; set; }
}

/// <summary>One program on the AutoClicker blacklist: while it runs or is in front, the native clicker is locked.</summary>
public sealed class BlacklistEntry
{
    /// <summary>File name with ".exe" (e.g. "ArmaReforgerSteam.exe"); compared case-insensitively, never a full path.</summary>
    public string ExeName { get; set; } = "";

    /// <summary>Label for the list; the exe is the identity, this is only for people.</summary>
    public string DisplayName { get; set; } = "";
}

/// <summary>
/// The "Gaming Utilities" widget's own state: the AutoClicker blacklist, whether the anti-cheat warning was acknowledged, the
/// last selected tab and the native clicker's settings. Every field has an initializer, so a settings file written before the section existed loads the defaults.
/// "Blacklist ignorieren" is deliberately NOT here: it lasts for one clipper session only.
/// </summary>
public sealed class AutoClickerSettings
{
    public List<BlacklistEntry> Blacklist { get; set; } = new();

    /// <summary>The user pressed "Verstanden" on the anti-cheat warning; the banner stays hidden from then on.</summary>
    public bool WarningAcknowledged { get; set; }

    /// <summary>Last selected tab of the Gaming Utilities widget: "Crosshair" or "AutoClicker".</summary>
    public string GamingUtilitiesTab { get; set; } = "Crosshair";

    /// <summary>The native clicker (schema v12). The blacklist above is its blacklist too.</summary>
    public ClickerSettings Clicker { get; set; } = new();
}

/// <summary>
/// The four corners the overlay could sit in before 0.17.0. Kept only so a settings.json written back then still
/// loads (see <see cref="PerfOverlaySettings.LegacyCorner"/>); the overlay itself uses <see cref="OverlayAnchor"/>.
/// </summary>
public enum ScreenCorner { TopLeft, TopRight, BottomLeft, BottomRight }

/// <summary>Where the performance overlay sits: eight fixed places on the monitor, or <see cref="Free"/> (dragged there).</summary>
public enum OverlayAnchor { TopLeft, TopCenter, TopRight, MiddleLeft, MiddleRight, BottomLeft, BottomCenter, BottomRight, Free }

/// <summary>
/// A dragged-to place of the overlay. Stored relative to ONE edge of ONE monitor, so a resolution change keeps its
/// proportions and a growing overlay (more values, bigger scale) keeps that edge where it is.
/// </summary>
public sealed class OverlayFreePlace
{
    /// <summary>Device name of the monitor (<c>\\.\DISPLAY1</c>). A monitor that is gone means the primary one.</summary>
    public string Monitor { get; set; } = "";
    /// <summary>Which horizontal edge the distance is measured from: 0 left, 1 centre, 2 right.</summary>
    public int HEdge { get; set; }
    /// <summary>Which vertical edge the distance is measured from: 0 top, 1 middle, 2 bottom.</summary>
    public int VEdge { get; set; }
    /// <summary>Distance from that edge as a fraction of the monitor's width (from the centre: signed, to the right).</summary>
    public double RelDX { get; set; }
    /// <summary>Distance from that edge as a fraction of the monitor's height (from the middle: signed, downwards).</summary>
    public double RelDY { get; set; }
}

/// <summary>Panel behind the overlay numbers (Aus / Schwarz / Violett).</summary>
public enum OverlayBackground { Off, Black, Violet }

/// <summary>Colour presets for the overlay's metric names and values.</summary>
public enum OverlayColor { White, Gray, Orange, Green, Cyan, Yellow, Red }

/// <summary>
/// On-screen performance overlay: bare numbers (optionally with small history graphs) in
/// a corner of the primary monitor, always click-through. Hidden from stream and clips by
/// default — it is a personal readout like the crosshair.
///
/// Every field has an initializer, so a settings file written before a field existed simply
/// loads the default — no schema migration needed.
/// </summary>
public sealed class PerfOverlaySettings
{
    public bool Enabled { get; set; }
    /// <summary>One of eight places on the primary monitor, or <see cref="OverlayAnchor.Free"/> (then <see cref="Free"/> holds the spot).</summary>
    public OverlayAnchor Anchor { get; set; } = OverlayAnchor.TopRight;
    /// <summary>Only meaningful while <see cref="Anchor"/> is <see cref="OverlayAnchor.Free"/>; null otherwise.</summary>
    public OverlayFreePlace? Free { get; set; }

    /// <summary>
    /// Reads the "Corner" key of a settings.json written before 0.17.0 into <see cref="Anchor"/> (the four corners map
    /// to the same places). Never written back: the getter is always null and null is not serialised.
    /// </summary>
    [JsonPropertyName("Corner")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public ScreenCorner? LegacyCorner
    {
        get => null;
        set
        {
            if (value is { } c)
                Anchor = c switch
                {
                    ScreenCorner.TopLeft => OverlayAnchor.TopLeft,
                    ScreenCorner.BottomLeft => OverlayAnchor.BottomLeft,
                    ScreenCorner.BottomRight => OverlayAnchor.BottomRight,
                    _ => OverlayAnchor.TopRight
                };
        }
    }
    /// <summary>0.75 … 2.0.</summary>
    public double Scale { get; set; } = 1.0;
    public bool ShowGraphs { get; set; } = true;
    /// <summary>true = invisible in stream, clips, recordings and screenshots.</summary>
    public bool HideFromCapture { get; set; } = true;

    public bool ShowCpu { get; set; } = true;
    public bool ShowGpu { get; set; } = true;
    public bool ShowGpuTemp { get; set; } = true;
    public bool ShowGpuFan { get; set; }
    public bool ShowRam { get; set; } = true;
    public bool ShowVram { get; set; } = true;
    public bool ShowClock { get; set; }

    // ---- Phase 8b: Adrenalin-style overlay ----

    /// <summary>true = the overlay appears only while a game is in front (<see cref="Services.GameDetector"/>).</summary>
    public bool OnlyWhenGame { get; set; }
    /// <summary>Width and height of the history graphs, 0.5 … 2.0.</summary>
    public double GraphScale { get; set; } = 1.0;
    /// <summary>1 … 3; the values flow column-wise.</summary>
    public int Columns { get; set; } = 1;
    public OverlayBackground Background { get; set; } = OverlayBackground.Off;
    /// <summary>0 (opaque) … 100 (invisible) — like Adrenalin's "Transparenz". Only matters with a background.</summary>
    public int BackgroundTransparency { get; set; } = 35;
    /// <summary>The former accent colour (WKI orange).</summary>
    public OverlayColor NameColor { get; set; } = OverlayColor.Orange;
    public OverlayColor ValueColor { get; set; } = OverlayColor.White;

    // FPS values: opt-in, each one starts the passive FPS measurement while ticked and visible.
    public bool ShowFps { get; set; }
    public bool ShowFrameTime { get; set; }
    public bool ShowLow1 { get; set; }
    public bool ShowLow01 { get; set; }
    public bool ShowStutter { get; set; }

    // From the GPU driver's node / adapter perf data; shown only when the driver reports a value.
    public bool ShowGpuClock { get; set; }
    public bool ShowGpuVoltage { get; set; }
    public bool ShowVramClock { get; set; }
}

/// <summary>
/// Short feedback sounds (clip saved, screenshot, recording start/stop, error). The section has
/// an initializer for every value, so a settings file written before it existed simply loads
/// the defaults - no schema migration needed.
/// </summary>
public sealed class SoundSettings
{
    /// <summary>Master switch.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>0..1, applied on top of the device volume.</summary>
    public double Volume { get; set; } = 0.6;
    /// <summary>MMDevice id (or friendly name) of the output. null = Windows default render device.</summary>
    public string? DeviceId { get; set; }

    public bool ClipSaved { get; set; } = true;
    public bool Screenshot { get; set; } = true;
    /// <summary>Covers both the start and the stop cue.</summary>
    public bool Recording { get; set; } = true;
    public bool Errors { get; set; } = true;

    /// <summary>Optional own .wav per cue, keyed by the cue name (e.g. "ClipSaved").</summary>
    public Dictionary<string, string> CustomFiles { get; set; } = new();
}

/// <summary>WhatsApp Web widget.</summary>
public sealed class WhatsAppSettings
{
    /// <summary>
    /// Muted by default: message tones and voice notes would otherwise end up in the
    /// stream's desktop audio and in clips.
    /// </summary>
    public bool Muted { get; set; } = true;
    /// <summary>Page zoom of the web view (Ctrl + mouse wheel).</summary>
    public double Zoom { get; set; } = 1.0;
}

/// <summary>Go-live checklist + the automated start sequence.</summary>
public sealed class PreflightSettings
{
    /// <summary>OBS audio input treated as "the microphone" in the checklist.</summary>
    public string MicInputName { get; set; } = "Mikrofon";
    /// <summary>Scene shown while the countdown runs (your "Starting Soon" screen).</summary>
    public string StartScene { get; set; } = "Start";
    /// <summary>Scene switched to after the countdown.</summary>
    public string TargetScene { get; set; } = "Arma Reforger";
    /// <summary>Seconds between going live and the switch to the target scene.</summary>
    public int CountdownSeconds { get; set; } = 30;
    /// <summary>Turn OBS's replay buffer on as part of the sequence.</summary>
    public bool StartReplayBuffer { get; set; } = true;
}

public sealed class ObsConnectionSettings
{
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 4455;
    /// <summary>
    /// DPAPI-protected (CurrentUser) base64 — never the plaintext password.
    /// null/empty = no password (OBS with auth disabled).
    /// </summary>
    public string? PasswordProtected { get; set; }
    public bool AutoConnect { get; set; } = true;
}

/// <summary>One tile of the stream-deck grid.</summary>
public sealed class StreamButtonConfig
{
    /// <summary>Grid slot index (row-major). Also the identity for the hotkey routing.</summary>
    public int Slot { get; set; }
    public string Label { get; set; } = "";
    /// <summary>Tile background as #RRGGBB.</summary>
    public string Color { get; set; } = "#3A3A44";
    public StreamAction Action { get; set; } = StreamAction.SetScene;
    /// <summary>Scene name / input name, depending on the action.</summary>
    public string? Param { get; set; }
    /// <summary>Second parameter — the scene-item name for ToggleSceneItem.</summary>
    public string? Param2 { get; set; }
    /// <summary>Optional global hotkey. null / Key==0 = none.</summary>
    public HotkeyBinding? Hotkey { get; set; }
}

/// <summary>What a stream-deck button does in OBS (obs-websocket v5 requests).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum StreamAction
{
    SetScene,               // SetCurrentProgramScene {Param = scene}
    ToggleStream,
    StartStream,
    StopStream,
    ToggleRecord,
    PauseResumeRecord,      // PauseRecord/ResumeRecord depending on state
    SaveReplayBuffer,       // OBS's own replay buffer — NOT the clipper's F9 buffer
    ToggleReplayBuffer,
    ToggleInputMute,        // {Param = input name}
    ToggleSceneItem,        // {Param = scene, Param2 = item name}
    ToggleVirtualCam,
    StudioModeTransition
}

/// <summary>Settings for the instant-GIF export (last N seconds of the buffer as a GIF).</summary>
public sealed class GifSettings
{
    /// <summary>How many seconds from the end of the buffer to turn into a GIF.</summary>
    public int DurationSeconds { get; set; } = 5;
    /// <summary>GIF frame rate — kept low; GIFs balloon in size fast.</summary>
    public int Framerate { get; set; } = 15;
    /// <summary>GIF width in pixels (height keeps aspect). 0 = source width.</summary>
    public int Width { get; set; } = 640;
}

public sealed class HotkeyBinding
{
    public HotkeyModifier Modifiers { get; set; }
    public uint Key { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum WidgetId { Capture, Audio, Gallery, Performance, Settings, Crosshair, Streaming, Mixer, Preflight, Chat, Music, Sources, Spotify, WhatsApp }

/// <summary>
/// The PNG crosshair overlay: which image from the library is active, where it sits
/// and how it is tinted. The image files themselves live in the crosshair library
/// (%APPDATA%\WKI_Clipper\crosshairs) — only the id is stored here.
/// </summary>
public sealed class CrosshairSettings
{
    /// <summary>Master switch — the overlay is shown when true (toggled by Ctrl+Alt+C).</summary>
    public bool Enabled { get; set; }
    /// <summary>Id of the active library entry. null = none selected yet.</summary>
    public string? ActiveId { get; set; }
    /// <summary>
    /// Screen position of the crosshair's CENTER in virtual-desktop pixels.
    /// null = not placed yet → centered on the primary screen. (Nullable rather than
    /// NaN: JsonSerializer refuses to write NaN, which would break settings saving.)
    /// </summary>
    public double? CenterX { get; set; }
    public double? CenterY { get; set; }
    /// <summary>
    /// Snap dragging to a grid anchored at the MONITOR CENTER — so the exact center is
    /// always hittable and offsets stay symmetric.
    /// </summary>
    public bool SnapToGrid { get; set; } = true;
    /// <summary>Grid step in pixels.</summary>
    public int GridSize { get; set; } = 25;
    /// <summary>Render scale, 1.0 = native PNG size.</summary>
    public double Scale { get; set; } = 1.0;
    /// <summary>0..1 window opacity.</summary>
    public double Opacity { get; set; } = 1.0;
    /// <summary>-1..+1, 0 = unchanged.</summary>
    public double Brightness { get; set; }
    /// <summary>0.5..2.0, 1 = unchanged.</summary>
    public double Contrast { get; set; } = 1.0;
    /// <summary>0..2, 1 = unchanged (0 = grayscale).</summary>
    public double Saturation { get; set; } = 1.0;
    /// <summary>Optional color tint multipliers, 1 = unchanged.</summary>
    public double RedGain { get; set; } = 1.0;
    public double GreenGain { get; set; } = 1.0;
    public double BlueGain { get; set; } = 1.0;
}

/// <summary>
/// One floating widget's persisted placement. Position is stored relative to the
/// monitor named by <see cref="MonitorDeviceName"/> (a GDI name - an adapter source slot,
/// not stable: it can change after replugging or a driver reset); on load it is clamped
/// back onto a visible work area.
/// </summary>
public sealed class WidgetState
{
    public WidgetId Id { get; set; }
    /// <summary>Shown when the board is open.</summary>
    public bool Visible { get; set; } = true;
    /// <summary>Stays visible over the game after the board closes.</summary>
    public bool Pinned { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    /// <summary>GDI name (<c>\\.\DISPLAYn</c>, an adapter slot, not stable) of the monitor the position is relative to. null = primary.</summary>
    public string? MonitorDeviceName { get; set; }
    /// <summary>
    /// Window opacity 0.3–1.0 (property initializer = default for settings files
    /// written before this existed). Hovering temporarily restores full opacity.
    /// </summary>
    public double Opacity { get; set; } = 1.0;
    /// <summary>
    /// When pinned and the board is closed, let mouse clicks pass straight through to
    /// whatever is underneath (WS_EX_TRANSPARENT). For read-only overlays like chat.
    /// </summary>
    public bool ClickThrough { get; set; }
    /// <summary>
    /// Hidden from every screen capture (stream, clips, recordings, screenshots) via
    /// WDA_EXCLUDEFROMCAPTURE, while staying visible on the user's own screen.
    /// </summary>
    public bool ExcludeFromCapture { get; set; }
    /// <summary>
    /// Window CENTER as a fraction (0..1) of the monitor's work area — the scale- and
    /// resolution-independent place. null = saved by a version before v0.13 (then X/Y,
    /// which were effectively pixels at 100 % scaling, are used once).
    /// </summary>
    public double? RelX { get; set; }
    public double? RelY { get; set; }
}

public sealed class WidgetSettings
{
    public List<WidgetState> Widgets { get; set; } = DefaultLayout();

    /// <summary>
    /// "Raster" switch: widgets snap to a grid and to each other and never overlap.
    /// Off by default — turning it on rearranges the current layout.
    /// </summary>
    public bool Snap { get; set; }

    /// <summary>
    /// With the grid on: let widgets lie on top of each other (stacking) instead of
    /// making them step aside. Snapping to grid and edges stays active. Off by default.
    /// </summary>
    public bool AllowOverlap { get; set; }

    /// <summary>The board's sidebar shows icons only.</summary>
    public bool SidebarCollapsed { get; set; }

    /// <summary>
    /// The five built-in widgets at sensible starting sizes/offsets. Positions are
    /// left at 0,0 here and laid out on first show by the host (staggered), so a
    /// fresh install doesn't need monitor geometry baked into the model.
    /// </summary>
    public static List<WidgetState> DefaultLayout() => new()
    {
        new WidgetState { Id = WidgetId.Capture,     Visible = true,  Width = 360, Height = 430 },
        new WidgetState { Id = WidgetId.Audio,       Visible = true,  Width = 380, Height = 500 },
        new WidgetState { Id = WidgetId.Gallery,     Visible = true,  Width = 520, Height = 560 },
        new WidgetState { Id = WidgetId.Performance, Visible = true,  Width = 320, Height = 300 },
        new WidgetState { Id = WidgetId.Settings,    Visible = false, Width = 480, Height = 540 },
        new WidgetState { Id = WidgetId.Crosshair,   Visible = false, Width = 400, Height = 560 },
        new WidgetState { Id = WidgetId.Streaming,   Visible = false, Width = 460, Height = 520 },
        new WidgetState { Id = WidgetId.Mixer,       Visible = false, Width = 400, Height = 340 },
        new WidgetState { Id = WidgetId.Sources,     Visible = false, Width = 360, Height = 480 },
        new WidgetState { Id = WidgetId.Preflight,   Visible = false, Width = 420, Height = 460 },
        // Chat defaults to click-through: pinned over a game it must never eat a shot.
        new WidgetState { Id = WidgetId.Chat,        Visible = false, Width = 360, Height = 480, ClickThrough = true },
        new WidgetState { Id = WidgetId.Music,       Visible = false, Width = 420, Height = 520 },
        new WidgetState { Id = WidgetId.Spotify,     Visible = false, Width = 400, Height = 230 },
        // WhatsApp: private by default (never in stream or clips) and click-through when
        // pinned, like chat — open the board to type.
        new WidgetState { Id = WidgetId.WhatsApp,    Visible = false, Width = 1000, Height = 680,
                          ClickThrough = true, ExcludeFromCapture = true },
    };

    /// <summary>Returns the stored state for an id, creating a default if missing.</summary>
    public WidgetState GetOrAdd(WidgetId id)
    {
        foreach (var w in Widgets) if (w.Id == id) return w;
        var created = DefaultLayout().Find(w => w.Id == id) ?? new WidgetState { Id = id, Width = 360, Height = 400 };
        Widgets.Add(created);
        return created;
    }
}

[System.Flags]
public enum HotkeyModifier : uint
{
    None    = 0,
    Alt     = 0x0001,
    Control = 0x0002,
    Shift   = 0x0004,
    Win     = 0x0008,
    NoRepeat = 0x4000
}
