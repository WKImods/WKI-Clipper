using System;
using System.Windows;
using WKI_Clipper.Models;
using WKI_Clipper.ViewModels;
using WKI_Clipper.Services;

namespace WKI_Clipper.Views;

/// <summary>
/// A button that shows a global hotkey and, when clicked, captures the next key combination (Esc cancels, clicking elsewhere
/// aborts) - the same press-to-bind pattern as the hotkey page and the stream-deck tile dialog, in one reusable control.
/// A combination is only accepted when <c>collision</c> finds no owner for it (the clipper's own hotkeys, the tiles, other shortcuts).
/// Unbound is the default and shows as "-".
/// </summary>
public sealed class HotkeyCaptureButton : Button
{
    private readonly Func<HotkeyBinding, string?> _collision;
    private readonly HotkeyCapture _capture;

    /// <summary>The bound combination, or null.</summary>
    public HotkeyBinding? Binding { get; private set; }

    /// <summary>The user bound a new combination or cleared it (null).</summary>
    public event Action<HotkeyBinding?>? BindingChanged;

    /// <summary>Something to tell the user ("taken by ...").</summary>
    public event Action<string>? Notice;

    /// <summary>True from the click until the combination, Esc or a click elsewhere ended the capture.</summary>
    public bool IsCapturing { get; private set; }

    /// <summary>The capture is over (bound, cancelled or aborted). The owner may rebuild around the button now - not before: removing a capturing button from the tree aborts it.</summary>
    public event Action? CaptureEnded;

    /// <param name="collision">The owner of a combination that is taken, or null when it is free.</param>
    /// <param name="suspendHotkeys">See <see cref="HotkeyCapture"/>.</param>
    public HotkeyCaptureButton(HotkeyBinding? binding, Func<HotkeyBinding, string?> collision, Action<bool>? suspendHotkeys = null)
    {
        _collision = collision;
        _capture = new HotkeyCapture(suspendHotkeys);
        Binding = binding is { Key: not 0 } ? binding : null;
        // The theme styles exactly "Button" (an implicit style does not reach a subclass): take that look.
        Style = (Style)Application.Current.FindResource(typeof(Button));
        MinWidth = 140;
        MinHeight = 28;
        Padding = new Thickness(10, 3, 10, 3);
        ShowBinding();
        Click += (_, _) => StartCapture();
    }

    private void ShowBinding()
        => Content = Binding is { } b ? HotkeyEntryViewModel.Describe(b) : L.T("— (kein Hotkey)", "— (no hotkey)");

    /// <summary>Binds <paramref name="candidate"/> unless it is taken (then the user is told who has it). True when bound.</summary>
    internal bool Accept(HotkeyBinding candidate)
    {
        if (candidate.Key == 0) return false;
        var clash = _collision(candidate);
        if (clash != null)
        {
            Notice?.Invoke(L.T($"Kombination ist schon belegt: {clash}. Eine andere wählen.", $"That combination is already taken: {clash}. Pick another."));
            ShowBinding();
            return false;
        }
        Binding = candidate;
        ShowBinding();
        BindingChanged?.Invoke(candidate);
        return true;
    }

    /// <summary>Unbinds. Nothing happens (and nothing is raised) when there was no hotkey.</summary>
    public void Clear()
    {
        if (Binding == null) return;
        Binding = null;
        ShowBinding();
        BindingChanged?.Invoke(null);
    }

    private void StartCapture()
    {
        if (!_capture.Start(this, OnCaptured)) return;
        IsCapturing = true;
        Content = L.T("Drücke Tastenkombi…  (Esc abbrechen)", "Press a key combo…  (Esc to cancel)");
        Background = (System.Windows.Media.Brush)Application.Current.FindResource("AccentBrush");
        Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("OnAccentBrush");   // the prompt sits on the accent
    }

    private void OnCaptured(HotkeyBinding? candidate)
    {
        if (candidate != null) Accept(candidate);   // still capturing for the owner: a rebuild it triggers waits for CaptureEnded
        IsCapturing = false;
        ClearValue(BackgroundProperty);   // back to the theme's button look
        ClearValue(ForegroundProperty);
        ShowBinding();
        CaptureEnded?.Invoke();
    }
}
