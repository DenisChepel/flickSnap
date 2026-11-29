using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FlickSnap.Localization;
using FlickSnap.UI.Controls;
using FlickSnap.UI.Controls.Tray;
using FlickSnap.UI.DrawOnScreen;
using FlickSnap.Util;

namespace FlickSnap.UI.Dialogs.ColorPicker;

public sealed class EditorColorPalette : ContentControl
{
    private DrawColorPalette _palette;
    private DrawEyedropper _eyedropper;
    private Popup _popup;
    private Action _restoreLightDismiss;
    private TopLevel _keyRoot;
    private Action<Color> _write;
    private Color _original;
    private Color _color;

    internal event EventHandler Canceled;

    internal void Reset(Color initial, Action<Color> write, Popup popup = null)
    {
        if (_palette == null)
            CreatePalette();

        _popup = popup;
        _original = _color = initial;
        _write = write;
        _palette.Seed(initial);
    }

    private void CreatePalette()
    {
        var dropper = new ToolButton
        {
            IsVisible = ScreenPixels.IsSupported,
            IsEnabled = ScreenPixels.IsAvailable,
        };
        ToolTip.SetShowOnDisabled(dropper, true);
        ToolTip.SetTip(dropper, dropper.IsEnabled ? Loc.T("Draw_ColorEyedropper") : EyedropperButton.PermissionTip);
        _palette = new DrawColorPalette(Size.Infinity, dropper, editorFrame: true);
        _palette.ColorPicked += Write;
        _eyedropper = new DrawEyedropper(color => _palette.ApplyColor(color), zoom: null, pan: null,
            stopped: RestoreLightDismiss);
        dropper.Click += (_, _) => StartPicking(dropper);
        AddHandler(PointerPressedEvent, _palette.OnPointerPressed, RoutingStrategies.Tunnel);
        // The frame uses the editor theme's border even though the palette controls are dark.
        this.Bind(BorderBrushProperty, new DynamicResourceExtension("SemiColorBorder"));
        _palette.Frame.Bind(BorderBrushProperty, this.GetObservable(BorderBrushProperty));
        Content = new ThemeVariantScope { RequestedThemeVariant = ThemeVariant.Dark, Child = _palette.Frame };
    }

    private void StartPicking(ToolButton dropper)
    {
        var popup = _popup;
        if (_eyedropper.IsPicking || TopLevel.GetTopLevel(popup?.PlacementTarget ?? this) is not Window owner)
            return;

        ToolTip.SetIsOpen(dropper, false);
        if (popup != null)
        {
            var lightDismiss = popup.IsLightDismissEnabled;
            popup.SetCurrentValue(Popup.IsLightDismissEnabledProperty, false);
            _restoreLightDismiss = () => popup.SetCurrentValue(Popup.IsLightDismissEnabledProperty, lightDismiss);
        }

        try
        {
            _eyedropper.Start(owner);
        }
        finally
        {
            if (!_eyedropper.IsPicking)
                RestoreLightDismiss();
        }
    }

    private void RestoreLightDismiss()
    {
        var restore = _restoreLightDismiss;
        _restoreLightDismiss = null;
        restore?.Invoke();
    }

    private void Write(Color color)
    {
        if (_color == color)
            return;

        _color = color;
        _write?.Invoke(color);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _keyRoot = TopLevel.GetTopLevel(this);
        _keyRoot?.AddHandler(KeyDownEvent, HandleKeyDown, RoutingStrategies.Tunnel);
        Dispatcher.UIThread.Post(() =>
        {
            if (IsLoaded)
                _palette?.FocusSquare();
        }, DispatcherPriority.Background);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _keyRoot?.RemoveHandler(KeyDownEvent, HandleKeyDown);
        _keyRoot = null;
        _eyedropper?.Stop();
        _popup = null;
        if (_write != null && _color != _original)
            RecentColorHistory.Add(_color);
        _write = null;
        base.OnDetachedFromVisualTree(e);
    }

    internal void HandleKeyDown(object sender, KeyEventArgs e)
    {
        if (_palette.OwnsFormatKey(e))
            return;

        if (e.Key == Key.Enter && e.Source is not TraySwatch)
        {
            _palette.TryCommitHex(e);
            if (!e.Handled)
                Canceled?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (_eyedropper.IsPicking)
                _eyedropper.Stop();
            else
            {
                Write(_original);
                Canceled?.Invoke(this, EventArgs.Empty);
            }
            e.Handled = true;
        }
    }
}
