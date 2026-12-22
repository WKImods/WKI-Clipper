using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using WKI_Clipper.Models;
using WKI_Clipper.Views;
using Xunit;
using Button = System.Windows.Controls.Button;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace WKI_Clipper.Tests;

/// <summary>
/// Press-to-bind: the clipper's own hotkeys are off exactly while a button captures (F9 would save a clip instead of reaching the
/// button), and every way out ends the capture once. Handlers are raised directly: no window, no real input.
/// </summary>
[Collection("WpfApplication")]
public sealed class HotkeyCaptureTests
{
    private const uint Vk24 = 0x87;

    /// <summary>A key event needs a source; this one is nothing but a name tag.</summary>
    private sealed class TagSource : PresentationSource
    {
        protected override System.Windows.Media.CompositionTarget GetCompositionTargetCore() => null!;
        public override System.Windows.Media.Visual RootVisual { get; set; } = null!;
        public override bool IsDisposed => false;
    }

    private sealed class Rig
    {
        public readonly List<bool> Suspends = new();
        public readonly List<HotkeyBinding?> Ended = new();
        public readonly Button Button = new();
        public readonly HotkeyCapture Capture;

        public Rig() => Capture = new HotkeyCapture(Suspends.Add);

        public bool Start(Button? button = null) => Capture.Start(button ?? Button, Ended.Add);
        public bool HotkeysOff => Suspends.Count(s => s) > Suspends.Count(s => !s);
    }

    private static void Press(UIElement target, Key key)
        => target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, new TagSource(), Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });

    private static void LoseFocus(UIElement target)
        => target.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, Environment.TickCount, target, null) { RoutedEvent = Keyboard.LostKeyboardFocusEvent });

    private static T OnSta<T>(Func<T> body) => WpfTestSupport.OnSta(() => { WpfTestSupport.EnsureTheme(); return body(); });

    [Fact]
    public void The_hotkeys_are_off_from_the_start_until_the_key_and_the_binding_is_handed_over_before_they_come_back()
    {
        var r = OnSta(() =>
        {
            var log = new List<string>();
            var button = new Button();
            var capture = new HotkeyCapture(off => log.Add(off ? "off" : "on"));

            capture.Start(button, b => log.Add("bound " + b?.Key));
            Press(button, Key.LeftCtrl);      // a modifier alone is not a hotkey yet
            Press(button, Key.F24);
            Press(button, Key.F23);           // nobody listens any more
            return log;
        });

        Assert.Equal(new[] { "off", "bound " + Vk24, "on" }, r);
    }

    [Theory]
    [InlineData("Esc")]
    [InlineData("focus")]
    [InlineData("unloaded")]
    [InlineData("cancel")]
    public void Every_way_out_ends_the_capture_once_and_brings_the_hotkeys_back(string wayOut)
    {
        var r = OnSta(() =>
        {
            var rig = new Rig();
            rig.Start();
            for (int i = 0; i < 2; i++)       // the second one finds nothing to end
            {
                switch (wayOut)
                {
                    case "Esc": Press(rig.Button, Key.Escape); break;
                    case "focus": LoseFocus(rig.Button); break;
                    case "unloaded": rig.Button.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent)); break;
                    default: rig.Capture.Cancel(); break;
                }
            }
            return (rig.Suspends, rig.Ended, rig.Capture.IsActive);
        });

        Assert.Equal(new[] { true, false }, r.Suspends);
        Assert.Equal(new HotkeyBinding?[] { null }, r.Ended);
        Assert.False(r.IsActive);
    }

    [Fact]
    public void A_second_start_on_the_same_button_is_ignored()
    {
        var r = OnSta(() =>
        {
            var rig = new Rig();
            bool first = rig.Start(), second = rig.Start();      // a double click
            Press(rig.Button, Key.Escape);
            Press(rig.Button, Key.Tab);                          // used to be bound by the leftover second handler
            return (first, second, rig.Suspends, rig.Ended);
        });

        Assert.True(r.first);
        Assert.False(r.second);
        Assert.Equal(new[] { true, false }, r.Suspends);
        Assert.Equal(new HotkeyBinding?[] { null }, r.Ended);
    }

    [Fact]
    public void Starting_on_another_button_ends_the_first_capture()
    {
        var r = OnSta(() =>
        {
            var rig = new Rig();
            var other = new Button();
            rig.Start();
            rig.Start(other);
            Press(rig.Button, Key.F24);       // not capturing any more
            var endedByThen = rig.Ended.Count;
            Press(other, Key.F24);
            return (endedByThen, rig.Ended, rig.HotkeysOff);
        });

        Assert.Equal(1, r.endedByThen);
        Assert.Equal(2, r.Ended.Count);
        Assert.Null(r.Ended[0]);
        Assert.Equal(Vk24, r.Ended[1]!.Key);
        Assert.False(r.HotkeysOff);
    }

    [Fact]
    public void The_hotkeys_come_back_even_when_storing_the_new_one_fails()
    {
        var r = OnSta(() =>
        {
            var suspends = new List<bool>();
            var button = new Button();
            var capture = new HotkeyCapture(suspends.Add);
            capture.Start(button, _ => throw new InvalidOperationException("disk full"));
            var thrown = Record.Exception(() => Press(button, Key.F24));
            return (suspends, thrown);
        });

        Assert.IsType<InvalidOperationException>(r.thrown);
        Assert.Equal(new[] { true, false }, r.suspends);
    }

    [Fact]
    public void Keys_the_caller_does_not_want_are_skipped()
    {
        var r = OnSta(() =>
        {
            var rig = new Rig();
            rig.Capture.Start(rig.Button, rig.Ended.Add, key => key == Key.NumLock);
            Press(rig.Button, Key.NumLock);
            var still = rig.Capture.IsActive;
            Press(rig.Button, Key.F24);
            return (still, rig.Ended);
        });

        Assert.True(r.still);
        Assert.Equal(Vk24, Assert.Single(r.Ended)!.Key);
    }

    [Fact]
    public void The_shortcut_editors_button_switches_the_hotkeys_off_while_it_captures()
    {
        var r = OnSta(() =>
        {
            var suspends = new List<bool>();
            var b = new HotkeyCaptureButton(null, _ => null, suspends.Add);
            b.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            var during = suspends.ToArray();
            Press(b, Key.F24);
            return (during, suspends, key: b.Binding?.Key);
        });

        Assert.Equal(new[] { true }, r.during);
        Assert.Equal(new[] { true, false }, r.suspends);
        Assert.Equal(Vk24, r.key);
    }
}
