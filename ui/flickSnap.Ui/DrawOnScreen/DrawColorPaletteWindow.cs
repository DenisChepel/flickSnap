using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using FlickSnap.Interop;
using FlickSnap.Localization;
using FlickSnap.UI.Controls;
using FlickSnap.UI.Controls.Tray;
using FlickSnap.UI.Dialogs.ColorPicker;
using FlickSnap.UI.Helpers;
using FlickSnap.Util;

namespace FlickSnap.UI.DrawOnScreen;

internal sealed class DrawColorPaletteWindow : Window
{
    internal const double ToolbarGap = 10;
    internal static IBrush HueRingBrush => DrawColorPalette.HueRingBrush;

    private readonly DrawColorPalette _palette;
    private readonly DrawEyedropper _eyedropper;

    public event Action<Color> ColorPicked;
    internal Size VisibleFrameSize => new(_palette.Frame.Width, _palette.Frame.Height);

    public DrawColorPaletteWindow(Color color, Size available, DrawEyedropper eyedropper = null)
    {
        _eyedropper = eyedropper;
        var dropper = new ToolButton
        {
            IsVisible = ScreenPixels.IsSupported,
            IsEnabled = ScreenPixels.IsAvailable,
        };
        var shortcuts = DrawHotkeys.ReadEyedropperShortcuts();
        var dropperLabel = Loc.T("Draw_ColorEyedropper");
        var dropperTip = shortcuts.Count != 0 && InteropLibrary.IsAvailable ? $"{dropperLabel} ({shortcuts})" : dropperLabel;
        ToolTip.SetShowOnDisabled(dropper, true);
        ToolTip.SetTip(dropper, dropper.IsEnabled ? dropperTip : EyedropperButton.PermissionTip);
        dropper.Click += (_, _) => StartPicking();
        _palette = new DrawColorPalette(available, dropper);
        _palette.Seed(color);
        _palette.ColorPicked += rgb => ColorPicked?.Invoke(rgb);
        Content = _palette.Frame;
        Width = VisibleFrameSize.Width + 2 * TrayTokens.GlowReserve;
        Height = VisibleFrameSize.Height + 2 * TrayTokens.GlowReserve;
        Title = Loc.T("Draw_CustomColor");
        WindowDecorations = WindowDecorations.None;
        WindowStartupLocation = WindowStartupLocation.Manual;
        ShowInTaskbar = false;
        CanResize = false;
        Topmost = true;
        Background = Brushes.Transparent;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        RequestedThemeVariant = ThemeVariant.Dark;
        CaptureExclusion.SetRole(this, CaptureRole.Toolbar);

        AddHandler(KeyDownEvent, OnPaletteKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnPaletteKeyUp, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, _palette.OnPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerWheelChangedEvent, (_, e) => _eyedropper?.RouteZoomWheel(this, e), RoutingStrategies.Tunnel);
        Opened += (_, _) => WindowNativeExtensions.RaiseTopmostNoActivate(this);
        Deactivated += (_, _) => _palette.RestoreHex();
        Closed += (_, _) => _eyedropper?.Stop(this);
    }

    private void StartPicking()
    {
        ToolTip.SetIsOpen(_palette.Dropper, false);
        _eyedropper?.Start(this);
    }

    internal void ApplyEyedropperColor(Color color) => _palette.ApplyColor(color);

    private void OnPaletteKeyDown(object sender, KeyEventArgs e)
    {
        if (_eyedropper?.RoutePanKey(e, held: true) == true)
            return;

        if (!_palette.IsHexFocused && DrawHotkeys.IsEyedropperGesture(e.Key, e.KeyModifiers))
        {
            StartPicking();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (_eyedropper?.IsPicking == true)
                _eyedropper.Stop();
            else if (_palette.IsHexFocused)
                _palette.CancelHexEdit();
            else
                Close();
            e.Handled = true;
        }
        else
            _palette.TryCommitHex(e);
    }

    private void OnPaletteKeyUp(object sender, KeyEventArgs e)
    {
        _eyedropper?.RoutePanKey(e, held: false);
    }

    internal static string FormatHex(Color color) => DrawColorPalette.FormatHex(color);

    internal static bool TryParseHex(string value, out Color color) => DrawColorPalette.TryParseHex(value, out color);

    /// <summary>Prefer the left side. Try the other edges before overlapping the toolbar.</summary>
    internal static PixelPoint Place(PixelRect toolbar, PixelPoint anchor, PixelRect work, PixelSize panel, int gap)
    {
        var width = Math.Min(panel.Width, work.Width);
        var height = Math.Min(panel.Height, work.Height);
        var x = toolbar.X - gap - width;
        var y = toolbar.Y;
        if (x < work.X)
        {
            if (toolbar.Right + gap + width <= work.Right)
                x = toolbar.Right + gap;
            else if (toolbar.Bottom + gap + height <= work.Bottom)
                (x, y) = (anchor.X, toolbar.Bottom + gap);
            else if (toolbar.Y - gap - height >= work.Y)
                (x, y) = (anchor.X, toolbar.Y - gap - height);
            else if (work.Right - toolbar.Right > toolbar.X - work.X)
                x = toolbar.Right + gap;
        }

        return new PixelPoint(Math.Clamp(x, work.X, work.Right - width), Math.Clamp(y, work.Y, work.Bottom - height));
    }
}
