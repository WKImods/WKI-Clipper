using System;
using System.IO;
using System.Linq;
using WKI_Clipper.Models;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

public sealed class ReleaseSettingsTests
{
    [Fact]
    public void Fresh_defaults_do_not_connect_to_a_personal_channel_or_use_a_personal_music_path()
    {
        var s = new AppSettings();
        Assert.Empty(s.Chat.Channel);
        Assert.False(s.Chat.AutoConnect);
        Assert.Empty(s.Music.Folder);
    }

    [Fact]
    public void Every_top_level_section_recovers_from_an_explicit_null()
    {
        foreach (var property in typeof(AppSettings).GetProperties().Where(p => p.PropertyType.IsClass))
        {
            var s = new AppSettings();
            property.SetValue(s, null);
            SettingsService.EnsureSections(s);
            Assert.NotNull(property.GetValue(s));
        }
    }

    [Fact]
    public void Nested_collections_and_connections_recover_without_losing_valid_settings()
    {
        var s = new AppSettings();
        s.Video.Framerate = 120;
        s.Streaming.Obs = null!;
        s.Streaming.Preflight = null!;
        s.Streaming.Buttons = null!;
        s.Widgets.Widgets = null!;
        s.Hotkeys[HotkeyActions.SaveReplay] = new HotkeyBinding { Key = 0x70 };
        s.Hotkeys["broken"] = null!;
        SettingsService.EnsureSections(s);
        Assert.NotNull(s.Streaming.Obs);
        Assert.NotNull(s.Streaming.Preflight);
        Assert.NotNull(s.Streaming.Buttons);
        Assert.NotEmpty(s.Widgets.Widgets);
        Assert.Equal(120, s.Video.Framerate);
        Assert.Equal(0x70u, s.Hotkeys[HotkeyActions.SaveReplay].Key);
        Assert.DoesNotContain(s.Hotkeys.Values, value => value is null);
    }

    [Fact]
    public void Invalid_widget_geometry_recovers_without_moving_valid_widgets()
    {
        var s = new AppSettings();
        var broken = s.Widgets.GetOrAdd(WidgetId.Capture);
        broken.Width = double.PositiveInfinity;
        broken.Height = -1;
        broken.Opacity = double.NaN;
        broken.X = double.NegativeInfinity;
        broken.RelX = 0.75;
        broken.RelY = double.NaN;
        var valid = s.Widgets.GetOrAdd(WidgetId.Audio);
        valid.Width = 511;
        valid.Height = 427;
        valid.Opacity = 0.45;
        valid.X = -500;
        valid.RelX = 0.65;
        valid.RelY = 0.5;

        SettingsService.EnsureSections(s);

        var defaults = WidgetSettings.DefaultLayout().Single(w => w.Id == WidgetId.Capture);
        Assert.Equal(defaults.Width, broken.Width);
        Assert.Equal(defaults.Height, broken.Height);
        Assert.Equal(1, broken.Opacity);
        Assert.Equal(0, broken.X);
        Assert.Null(broken.RelX);
        Assert.Null(broken.RelY);
        Assert.Equal(511, valid.Width);
        Assert.Equal(427, valid.Height);
        Assert.Equal(0.45, valid.Opacity);
        Assert.Equal(-500, valid.X);
        Assert.Equal(0.65, valid.RelX);
        Assert.Equal(0.5, valid.RelY);
    }

    [Fact]
    public void Legacy_shipped_chat_autoconnect_is_opt_in_but_custom_channels_survive()
    {
        var shipped = new AppSettings { SchemaVersion = 12 };
        shipped.Chat.Channel = "oskar_blitz";
        shipped.Chat.AutoConnect = true;
        SettingsService.MigrateIfNeeded(shipped);
        Assert.Equal("oskar_blitz", shipped.Chat.Channel);
        Assert.False(shipped.Chat.AutoConnect);

        var configured = new AppSettings { SchemaVersion = 12 };
        configured.Chat.Channel = "my_channel";
        configured.Chat.AutoConnect = true;
        SettingsService.MigrateIfNeeded(configured);
        Assert.True(configured.Chat.AutoConnect);
    }

    [Fact]
    public void A_current_schema_file_with_null_output_loads_safely()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wki_release_settings_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "settings.json");
        try
        {
            File.WriteAllText(file, "{\"SchemaVersion\":13,\"Output\":null}");
            var service = new SettingsService(dir);
            var settings = service.Load(createOutputDirectories: false);
            Assert.NotNull(settings.Output);
            Assert.False(service.IsFirstRun);
        }
        finally
        {
            foreach (var f in Directory.GetFiles(dir)) File.Delete(f);
            Directory.Delete(dir);
        }
    }
}
