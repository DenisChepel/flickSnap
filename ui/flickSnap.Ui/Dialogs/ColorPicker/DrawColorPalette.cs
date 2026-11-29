using System;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using FlickSnap.Localization;
using FlickSnap.UI.Controls;
using FlickSnap.UI.Controls.Tray;
using FlickSnap.UI.DrawOnScreen;
using FlickSnap.Util;

namespace FlickSnap.UI.Dialogs.ColorPicker;

internal sealed class DrawColorPalette
{
    private const double ContentPadding = 16;
    private const double EditorBorderThickness = 2;
    private const double EyedropperSize = 24;
    private const double TrackHeight = 16;
    private const double HueTrackGap = 12;
    private const double RowSpacing = HueTrackGap - (EyedropperSize - TrackHeight) / 2;
    private const double EyedropperIconSize = 14;
    private const double EyedropperIconPadding = (EyedropperSize - EyedropperIconSize) / 2;
    private const double ControlColumnGap = 10;
    private const string HexCaption = "Hex";
    private const double HexRowHeight = 25;
    private const double MarkerDiameter = 16;
    private const double InnerRingThickness = 4;
    private const double OuterRingThickness = InnerRingThickness + 1;
    private const double MarkerRadius = (MarkerDiameter - OuterRingThickness) / 2;
    private static readonly IPen OuterRing = new Pen(Brushes.Black, OuterRingThickness);
    private static readonly IPen InnerRing = new Pen(Brushes.White, InnerRingThickness);
    internal static IBrush HueRingBrush { get; } =
        WithHueSpectrum(new ConicGradientBrush { Center = RelativePoint.Center }).ToImmutable();
    private readonly SaturationValueSquare _square;
    private readonly ChannelSlider _hue;
    private readonly TextBox _hex;
    private readonly PaletteColorFields _fields;
    private readonly ChannelSlider _alpha;
    private readonly LinearGradientBrush _alphaGradient;
    private readonly WrapPanel _presets;
    private Color _color;
    private HsvColor _hsv;

    public event Action<Color> ColorPicked;

    internal FloatingTray Frame { get; }
    internal ToolButton Dropper { get; }
    internal bool IsHexFocused => _hex.IsFocused;
    internal bool OwnsFormatKey(KeyEventArgs e) => _fields?.OwnsFormatKey(e) == true;

    internal DrawColorPalette(Size available, ToolButton dropper, bool editorFrame = false)
    {
        var borderThickness = editorFrame ? EditorBorderThickness : TrayTokens.EngagedRing;
        var framePadding = ContentPadding + borderThickness;
        var frameInsets = 2 * framePadding;
        var controlsHeight = frameInsets + EyedropperSize + HexRowHeight + 2 * RowSpacing;
        var side = Math.Clamp(Math.Min(available.Width - frameInsets, available.Height - controlsHeight), 1, 208);
        _square = new SaturationValueSquare(side);
        AutomationProperties.SetName(_square, Loc.T("Draw_ColorSaturationValue"));
        _square.Changed += (s, v) => Choose(new HsvColor(_hsv.Hue, s, v));

        _hue = new PaletteSlider(WithHueSpectrum(new LinearGradientBrush()), hue => new HsvColor(hue, 1, 1).ToColor())
        {
            ValueMax = 360,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(_hue, Loc.T("Draw_ColorHue"));
        _hue.ValueChanged += (_, hue) => Choose(new HsvColor(hue, _hsv.Saturation, _hsv.Value));

        Dropper = dropper;
        dropper.Width = EyedropperSize;
        dropper.Height = EyedropperSize;
        dropper.CornerRadius = TrayTokens.Corner;
        dropper.Padding = new Thickness(EyedropperIconPadding);
        dropper.IconPath = (Geometry)Application.Current.FindResource("IconDrawColorDropper");
        AutomationProperties.SetName(dropper, Loc.T("Draw_ColorEyedropper"));
        _hex = new TextBox
        {
            Height = HexRowHeight, MinHeight = 0, Padding = new Thickness(7, 2),
            FontSize = 12, VerticalContentAlignment = VerticalAlignment.Center,
            Background = TrayTokens.SegBrush, Foreground = TrayTokens.FgBrush, BorderBrush = TrayTokens.Ring,
            // Keep pasted line breaks for validation. The palette handles Enter before the textbox.
            AcceptsReturn = true,
        };
        AutomationProperties.SetName(_hex, HexCaption);
        _hex.LostFocus += (_, _) => RestoreHex();
        var label = new TextBlock
        {
            Text = HexCaption, FontSize = 11, Foreground = TrayTokens.FgBrush, Opacity = 0.7,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        var colorControls = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = ControlColumnGap,
            RowDefinitions =
            {
                new RowDefinition(new GridLength(EyedropperSize)),
                new RowDefinition(new GridLength(HexRowHeight)),
            },
            RowSpacing = RowSpacing,
            Children = { dropper, _hue, label, _hex },
        };
        Grid.SetColumn(_hue, 1);
        Grid.SetRow(label, 1);
        Grid.SetRow(_hex, 1);
        Grid.SetColumn(_hex, 1);

        if (editorFrame)
        {
            _alphaGradient = Gradient(false);
            _alphaGradient.GradientStops.Add(new GradientStop(Colors.Transparent, 0));
            _alphaGradient.GradientStops.Add(new GradientStop(Colors.White, 1));
            _alpha = new PaletteSlider(_alphaGradient, _ => _color)
            {
                ValueMax = byte.MaxValue,
                Background = CheckerBrushes.Light,
            };
            var opacity = Loc.T("ColorPicker_Opacity");
            AutomationProperties.SetName(_alpha, opacity);
            _alpha.ValueChanged += (_, value) =>
            {
                Commit(Color.FromArgb((byte)Math.Round(value), _color.R, _color.G, _color.B));
                SyncControls();
            };
            colorControls.RowDefinitions.Insert(1, new RowDefinition(GridLength.Auto));
            colorControls.Children.Add(_alpha);
            Grid.SetRow(_alpha, 1);
            Grid.SetColumn(_alpha, 1);
            colorControls.Children.Remove(label);
            colorControls.Children.Remove(_hex);
            _fields = new PaletteColorFields();
            _fields.ColorEntered += color => ApplyColor(color);
            Grid.SetRow(_fields, 2);
            Grid.SetColumnSpan(_fields, 2);
            colorControls.Children.Add(_fields);

            _presets = new WrapPanel { Width = side, LineSpacing = 2 };
            for (var i = 0; i < DrawPalette.Colors.Count; i++)
            {
                var swatch = new TraySwatch { DotColor = DrawPalette.Colors[i] };
                var name = Loc.T(DrawPalette.ColorKeys[i]);
                AutomationProperties.SetName(swatch, name);
                ToolTip.SetTip(swatch, name);
                swatch.Click += (_, _) => ApplyColor(swatch.DotColor);
                _presets.Children.Add(swatch);
            }
        }

        var frame = new FloatingTray
        {
            Width = side + frameInsets,
            Height = editorFrame ? double.NaN : side + controlsHeight,
            IsEngaged = !editorFrame,
        };
        if (editorFrame)
        {
            frame.BorderThickness = new Thickness(borderThickness);
            frame.Shadow = default;
        }
        else
        {
            frame.Margin = new Thickness(TrayTokens.GlowReserve);
        }

        frame.Classes.Add("uniform-frame");
        var content = new StackPanel
        {
            Margin = new Thickness(framePadding),
            Spacing = RowSpacing,
            Children = { _square, colorControls },
        };
        if (_presets != null)
            content.Children.Add(_presets);
        frame.Items.Add(content);
        TrayTokens.EnsureAccentResources(frame);
        frame.Resources["ColorDialogAccentStrongBrush"] = new SolidColorBrush(AppStyles.CaptureAccentColor);
        Frame = frame;
    }

    internal void Seed(Color color) => ApplyColor(color, commit: false);

    internal void FocusSquare() => _square.Focus();

    internal void TryCommitHex(KeyEventArgs e)
    {
        if (_fields != null)
        {
            _fields.TryCommit(e);
            return;
        }

        if (e.Key != Key.Enter || !_hex.IsFocused)
            return;

        if (TryParseHex(_hex.Text, out var color))
            ApplyColor(color);
        else
            RestoreHex();
        _hex.SelectAll();
        e.Handled = true;
    }

    internal void OnPointerPressed(object sender, PointerPressedEventArgs e)
    {
        if (_hex.IsFocused && (e.Source as Visual)?.FindAncestorOfType<TextBox>(includeSelf: true) != _hex)
            CancelHexEdit();
    }

    internal void CancelHexEdit()
    {
        RestoreHex();
        TopLevel.GetTopLevel(Frame)?.FocusManager?.Focus(null, NavigationMethod.Unspecified, KeyModifiers.None);
    }

    internal void ApplyColor(Color color, bool commit = true)
    {
        if (_alpha == null)
            color = Color.FromRgb(color.R, color.G, color.B);

        if (color.R != _color.R || color.G != _color.G || color.B != _color.B)
        {
            var hsv = HsvColor.FromColor(Color.FromRgb(color.R, color.G, color.B));
            _hsv = new HsvColor(hsv.Saturation == 0 ? _hsv.Hue : hsv.Hue, hsv.Saturation, hsv.Value);
        }

        if (commit)
            Commit(color);
        else
            _color = color;

        SyncControls();
    }

    private void Choose(HsvColor hsv)
    {
        _hsv = hsv;
        var rgb = hsv.ToColor();
        Commit(Color.FromArgb(_color.A, rgb.R, rgb.G, rgb.B));
        SyncControls();
    }

    private void Commit(Color color)
    {
        _color = color;
        ColorPicked?.Invoke(color);
    }

    private void SyncControls()
    {
        _square.SetColor(_hsv);
        _hue.Value = _hsv.Hue;
        if (_alpha != null)
        {
            _alpha.Value = _color.A;
            _alphaGradient.GradientStops[0].Color = Color.FromArgb(0, _color.R, _color.G, _color.B);
            _alphaGradient.GradientStops[1].Color = Color.FromRgb(_color.R, _color.G, _color.B);
            _alpha.InvalidateVisual();
            foreach (TraySwatch swatch in _presets.Children)
                swatch.IsSelected = swatch.DotColor == _color;
        }
        RestoreHex();
    }

    internal void RestoreHex()
    {
        if (_fields != null)
            _fields.SetColor(_color);
        else
            _hex.Text = FormatHex(_color);
    }

    internal static string FormatHex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    internal static bool TryParseHex(string value, out Color color, bool includeAlpha = false)
    {
        var text = value.AsSpan();
        if (!text.IsEmpty && text[0] == '#')
            text = text[1..];
        // Number parsing also accepts trailing NULs, so check for literal ASCII hex digits.
        var hasAlpha = includeAlpha && text.Length == 8;
        if ((text.Length == 6 || hasAlpha) && text.IndexOfAnyExcept("0123456789ABCDEFabcdef".AsSpan()) < 0 &&
            uint.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var packed))
        {
            color = Color.FromUInt32(hasAlpha ? (packed << 24) | (packed >> 8) : 0xff000000 | packed);
            return true;
        }
        color = default;
        return false;
    }

    private static LinearGradientBrush Gradient(bool vertical) => new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(vertical ? 0 : 1, vertical ? 1 : 0, RelativeUnit.Relative),
    };

    private static T WithHueSpectrum<T>(T brush) where T : GradientBrush
    {
        for (var step = 0; step <= 6; step++)
            brush.GradientStops.Add(new GradientStop(new HsvColor(step * 60, 1, 1).ToColor(), step / 6.0));
        return brush;
    }

    private static void DrawColorMarker(DrawingContext context, Point center, Color color)
    {
        context.DrawEllipse(new SolidColorBrush(color), OuterRing, center, MarkerRadius, MarkerRadius);
        context.DrawEllipse(null, InnerRing, center, MarkerRadius, MarkerRadius);
    }

    private sealed class PaletteSlider : ChannelSlider
    {
        private readonly LinearGradientBrush _gradient;
        private readonly Func<double, Color> _thumbColor;

        public PaletteSlider(LinearGradientBrush gradient, Func<double, Color> thumbColor)
        {
            _gradient = gradient;
            _thumbColor = thumbColor;
            SliderBrush = gradient;
        }

        protected override double TrackThickness => DrawColorPalette.TrackHeight;
        protected override double ThumbRadius => MarkerDiameter / 2;

        protected override (double Start, double Length) GetThumbTravel(double width)
        {
            var inset = Math.Min(ThumbRadius, width / 2);
            return (inset, width - 2 * inset);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            // The color at the thumb center uses the same scale as pointer input.
            var (start, length) = GetThumbTravel(finalSize.Width);
            _gradient.StartPoint = new RelativePoint(start, 0, RelativeUnit.Absolute);
            _gradient.EndPoint = new RelativePoint(start + length, 0, RelativeUnit.Absolute);
            return base.ArrangeOverride(finalSize);
        }

        protected override void DrawThumb(DrawingContext context, Point center)
        {
            if (Bounds.Width >= MarkerDiameter)
                DrawColorMarker(context, center, _thumbColor(Value));
        }
    }

    private sealed class SaturationValueSquare : Control
    {
        private static readonly IBrush Shade = MakeShade();
        private readonly LinearGradientBrush _saturation = Gradient(false);
        private readonly DrawingBrush _surface;
        private HsvColor _color;

        public event Action<double, double> Changed;

        public SaturationValueSquare(double side)
        {
            Width = side;
            Height = side;
            Focusable = true;
            Cursor = new Cursor(StandardCursorType.Arrow);
            _saturation.GradientStops.Add(new GradientStop(Colors.White, 0));
            _saturation.GradientStops.Add(new GradientStop(Colors.Red, 1));

            // Composite the gradients before rounding their shared edge.
            var bounds = new RectangleGeometry(new Rect(0, 0, side, side));
            _surface = new DrawingBrush
            {
                Drawing = new DrawingGroup
                {
                    Children =
                    {
                        new GeometryDrawing { Brush = _saturation, Geometry = bounds },
                        new GeometryDrawing { Brush = Shade, Geometry = bounds },
                    },
                },
            };
        }

        public void SetColor(HsvColor color)
        {
            _color = color;
            _saturation.GradientStops[1].Color = new HsvColor(color.Hue, 1, 1).ToColor();
            InvalidateVisual();
        }

        public override void Render(DrawingContext ctx)
        {
            var rect = new Rect(Bounds.Size);
            ctx.DrawRectangle(_surface, null, rect, 6, 6);
            var center = new Point(rect.Width * _color.Saturation, rect.Height * (1 - _color.Value));
            DrawColorMarker(ctx, center, _color.ToColor());
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                return;
            Focus();
            e.Pointer.Capture(this);
            Sample(e);
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (e.Pointer.Captured == this)
                Sample(e);
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (e.Pointer.Captured != this)
                return;
            Sample(e);
            e.Pointer.Capture(null);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            var step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 0.1 : 0.01;
            var (s, v) = e.Key switch
            {
                Key.Left => (_color.Saturation - step, _color.Value),
                Key.Right => (_color.Saturation + step, _color.Value),
                Key.Down => (_color.Saturation, _color.Value - step),
                Key.Up => (_color.Saturation, _color.Value + step),
                _ => (double.NaN, double.NaN),
            };
            if (!double.IsNaN(s))
            {
                Changed?.Invoke(Math.Clamp(s, 0, 1), Math.Clamp(v, 0, 1));
                e.Handled = true;
            }
        }

        private void Sample(PointerEventArgs e)
        {
            if (Bounds.Width <= 0 || Bounds.Height <= 0)
                return;
            var p = e.GetPosition(this);
            Changed?.Invoke(Math.Clamp(p.X / Bounds.Width, 0, 1), 1 - Math.Clamp(p.Y / Bounds.Height, 0, 1));
            e.Handled = true;
        }

        private static IBrush MakeShade()
        {
            var brush = Gradient(true);
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 0));
            brush.GradientStops.Add(new GradientStop(Colors.Black, 1));
            return brush;
        }
    }
}
