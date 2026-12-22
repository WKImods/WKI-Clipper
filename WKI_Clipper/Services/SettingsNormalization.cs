using System;
using System.Linq;
using WKI_Clipper.Models;

namespace WKI_Clipper.Services;

internal static class SettingsNormalization
{
    internal const int MinVideoBitrate = 100_000;
    internal const int MaxVideoBitrate = 500_000_000;

    internal static void Ensure(AppSettings s)
    {
        s.Audio ??= new();
        s.Video ??= new();
        s.Capture ??= new();
        s.ReplayBuffer ??= new();
        s.Output ??= new();
        s.Hotkeys ??= AppSettings.HotkeyDefaults();
        s.Behavior ??= new();
        s.Widgets ??= new();
        s.Crosshair ??= new();
        s.Gif ??= new();
        s.Streaming ??= new();
        s.Chat ??= new();
        s.Music ??= new();
        s.Spotify ??= new();
        s.WhatsApp ??= new();
        s.PerfOverlay ??= new();
        s.Sounds ??= new();
        s.Discord ??= new();
        s.Gamepad ??= new();
        s.Shortcuts ??= new();
        s.Theme ??= new();
        s.AutoClicker ??= new();
        s.GameProfiles ??= new();
        s.Streaming.Obs ??= new();
        s.Streaming.Preflight ??= new();
        s.Streaming.Buttons ??= new();
        s.Streaming.Buttons.RemoveAll(b => b is null);
        s.Widgets.Widgets ??= WidgetSettings.DefaultLayout();
        s.Widgets.Widgets.RemoveAll(w => w is null);
        foreach (var widget in s.Widgets.Widgets)
        {
            if (!double.IsFinite(widget.Width) || widget.Width <= 0 ||
                !double.IsFinite(widget.Height) || widget.Height <= 0)
            {
                var defaults = WidgetSettings.DefaultLayout().Find(w => w.Id == widget.Id);
                if (!double.IsFinite(widget.Width) || widget.Width <= 0) widget.Width = defaults?.Width ?? 360;
                if (!double.IsFinite(widget.Height) || widget.Height <= 0) widget.Height = defaults?.Height ?? 400;
            }
            widget.Opacity = Finite(widget.Opacity, 0.3, 1, 1);
            if (!double.IsFinite(widget.X)) widget.X = 0;
            if (!double.IsFinite(widget.Y)) widget.Y = 0;
            if (widget.RelX is double x && !double.IsFinite(x) || widget.RelY is double y && !double.IsFinite(y))
            {
                widget.RelX = null;
                widget.RelY = null;
            }
        }
        s.Shortcuts.Items ??= new();
        s.Shortcuts.RecentGames ??= new();
        s.Shortcuts.Items.RemoveAll(i => i is null);
        s.Shortcuts.RecentGames.RemoveAll(i => i is null);
        foreach (var key in s.Hotkeys.Where(p => p.Value is null).Select(p => p.Key).ToArray())
            s.Hotkeys[key] = new HotkeyBinding();
        foreach (var (key, value) in AppSettings.HotkeyDefaults()) s.Hotkeys.TryAdd(key, value);

        var output = new OutputSettings();
        if (string.IsNullOrWhiteSpace(s.Output.ClipsFolder)) s.Output.ClipsFolder = output.ClipsFolder;
        if (string.IsNullOrWhiteSpace(s.Output.ScreenshotsFolder)) s.Output.ScreenshotsFolder = output.ScreenshotsFolder;
        if (string.IsNullOrWhiteSpace(s.Output.BufferFolder)) s.Output.BufferFolder = output.BufferFolder;
        if (string.IsNullOrWhiteSpace(s.Output.FilenameTemplate)) s.Output.FilenameTemplate = output.FilenameTemplate;
        s.Audio.MicDeviceId ??= "default";
        s.Audio.SystemDeviceId ??= "default";
        s.Audio.MicVolume = Finite(s.Audio.MicVolume, 0, 10, 2);
        s.Audio.SystemVolume = Finite(s.Audio.SystemVolume, 0, 10, 1);
        s.Audio.OffsetMilliseconds = Math.Clamp(s.Audio.OffsetMilliseconds, -5000, 5000);
        if (string.IsNullOrWhiteSpace(s.Video.Codec)) s.Video.Codec = "h264_amf";
        s.Video.Framerate = Math.Clamp(s.Video.Framerate, 1, 240);
        s.Video.Bitrate = Math.Clamp(s.Video.Bitrate, MinVideoBitrate, MaxVideoBitrate);
        s.ReplayBuffer.DurationSeconds = Math.Clamp(s.ReplayBuffer.DurationSeconds, 15, 1800);
        s.ReplayBuffer.SegmentDurationSeconds = Math.Clamp(s.ReplayBuffer.SegmentDurationSeconds, 1, 30);
        s.ReplayBuffer.MaxDiskMB = Math.Clamp(s.ReplayBuffer.MaxDiskMB, 256, 65536);
        s.ReplayBuffer.MinimumFreeDiskMB = Math.Clamp(s.ReplayBuffer.MinimumFreeDiskMB, 1024, 65536);
        s.ReplayBuffer.ClipActionSeconds ??= new ReplayBufferSettings().ClipActionSeconds;
        foreach (var (key, value) in new ReplayBufferSettings().ClipActionSeconds)
        {
            s.ReplayBuffer.ClipActionSeconds.TryAdd(key, value);
            s.ReplayBuffer.ClipActionSeconds[key] = Math.Clamp(s.ReplayBuffer.ClipActionSeconds[key], 15, 1800);
        }
        s.Chat.Channel ??= "";
        s.Chat.MaxMessages = Math.Clamp(s.Chat.MaxMessages, 20, 1000);
        s.Chat.FontSize = Finite(s.Chat.FontSize, 8, 40, 13);
        s.Music.Folder ??= "";
        s.Music.NowPlayingFile ??= new MusicSettings().NowPlayingFile;
        s.Music.NowPlayingTemplate ??= "{artist} - {title}";
        s.Streaming.Obs.Host = string.IsNullOrWhiteSpace(s.Streaming.Obs.Host) ? "127.0.0.1" : s.Streaming.Obs.Host;
        s.Streaming.Obs.Port = Math.Clamp(s.Streaming.Obs.Port, 1, 65535);
        s.Streaming.GridColumns = Math.Clamp(s.Streaming.GridColumns, 1, 12);
        s.Streaming.GridRows = Math.Clamp(s.Streaming.GridRows, 1, 12);
    }

    private static double Finite(double value, double min, double max, double fallback)
        => double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}
