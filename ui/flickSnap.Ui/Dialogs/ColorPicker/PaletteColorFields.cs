using System;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using FlickSnap.UI.Controls.Tray;
using FlickSnap.Localization;

namespace FlickSnap.UI.Dialogs.ColorPicker;

internal sealed class PaletteColorFields : Grid
{
    private readonly ComboBox _format;
    private readonly TextBox _hex;
    private readonly TextBox[] _rgb;
    private readonly TextBox _opacity;
    private Color _color;

    internal event Action<Color> ColorEntered;

    internal PaletteColorFields()
    {
        ColumnDefinitions = new ColumnDefinitions("Auto,*");
        ColumnSpacing = 4;
        _format = new ComboBox
        {
            ItemsSource = new[] { "Hex", "RGB" },
            SelectedIndex = 0,
            FontSize = 11,
            Height = 25,
            MinHeight = 0,
            Width = 74,
            MinWidth = 0,
            Background = TrayTokens.TrayBrush,
            Foreground = TrayTokens.FgBrush,
            BorderBrush = TrayTokens.Ring,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 0, 0, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(_format, "Hex / RGB");
        _hex = Field("Hex");
        _rgb = new[] { Field("R"), Field("G"), Field("B") };
        _opacity = ConfigureField(new OpacityTextBox(), "Opacity", Loc.T("ColorPicker_Opacity"));
        var channels = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*"), ColumnSpacing = 1 };
        for (var i = 0; i < _rgb.Length; i++)
        {
            _rgb[i].MaxLength = 3;
            _rgb[i].Padding = new Thickness(3, 0);
            _rgb[i].TextAlignment = TextAlignment.Center;
            AddCaretSpace(_rgb[i]);
            SetColumn(_rgb[i], i);
            channels.Children.Add(_rgb[i]);
        }

        var fields = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,38"),
            ColumnSpacing = 1,
            Children = { _hex, channels },
        };
        _opacity.Background = Brushes.Transparent;
        _opacity.Padding = new Thickness(2, 0);
        var suffix = new TextBlock
        {
            Text = "%", FontSize = 11, Opacity = 0.7, Foreground = TrayTokens.FgBrush,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        SetColumn(suffix, 1);
        var percent = new Border
        {
            Background = TrayTokens.SegBrush,
            CornerRadius = new CornerRadius(3),
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,14"),
                Children = { _opacity, suffix },
            },
        };
        SetColumn(percent, 1);
        fields.Children.Add(percent);
        SetColumn(fields, 1);
        Children.Add(_format);
        Children.Add(fields);
        channels.IsVisible = false;
        _format.SelectionChanged += (_, _) =>
        {
            _hex.IsVisible = _format.SelectedIndex == 0;
            channels.IsVisible = !_hex.IsVisible;
            SetColor(_color);
        };
    }

    private TextBox Field(string name) => ConfigureField(new TextBox(), name);

    private TextBox ConfigureField(TextBox box, string name, string label = null)
    {
        box.Name = name;
        box.Height = 25;
        box.MinHeight = 0;
        box.MinWidth = 0;
        box.Padding = new Thickness(4, 0);
        box.FontSize = 11;
        box.VerticalContentAlignment = VerticalAlignment.Center;
        box.Background = TrayTokens.SegBrush;
        box.Foreground = TrayTokens.FgBrush;
        box.BorderThickness = new Thickness(0);
        box.CornerRadius = new CornerRadius(3);
        box.AcceptsReturn = true;
        AutomationProperties.SetName(box, label ?? name);
        box.LostFocus += (_, _) => SetColor(_color);
        return box;
    }

    private static void AddCaretSpace(TextBox box)
    {
        // TextPresenter can round the caret back onto the last pixel of a tightly spaced digit.
        box.TemplateApplied += (_, e) =>
        {
            if (e.NameScope.Find<TextPresenter>("PART_TextPresenter") is { } presenter)
                presenter.LetterSpacing = 0.5;
        };
    }

    internal void SetColor(Color color)
    {
        _color = color;
        _hex.Text = $"{color.R:X2}{color.G:X2}{color.B:X2}";
        _rgb[0].Text = color.R.ToString(CultureInfo.InvariantCulture);
        _rgb[1].Text = color.G.ToString(CultureInfo.InvariantCulture);
        _rgb[2].Text = color.B.ToString(CultureInfo.InvariantCulture);
        _opacity.Text = OpacityPercent(color.A).ToString(CultureInfo.InvariantCulture);
    }

    // Reserve the endpoints for exact transparency and opacity.
    private static int OpacityPercent(byte alpha) => alpha is 0 or 255
        ? alpha * 100 / 255
        : Math.Clamp((int)Math.Round(alpha * 100d / 255), 1, 99);

    internal bool OwnsFormatKey(KeyEventArgs e) =>
        _format.IsDropDownOpen || (e.Key == Key.Enter && e.Source is Visual source
            && source.FindAncestorOfType<ComboBox>(includeSelf: true) == _format);

    internal void TryCommit(KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.Source is not Visual source
            || source.FindAncestorOfType<TextBox>(includeSelf: true) is not { } field
            || field.FindAncestorOfType<PaletteColorFields>() != this)
            return;

        if (TryRead(field, out var color))
            ColorEntered?.Invoke(color);
        SetColor(_color);
        field.SelectAll();
        e.Handled = true;
    }

    private bool TryRead(TextBox field, out Color color)
    {
        color = _color;
        if (field == _hex)
        {
            if (!DrawColorPalette.TryParseHex(field.Text, out var rgb, includeAlpha: true))
                return false;

            var alpha = field.Text.AsSpan().TrimStart('#').Length == 8 ? rgb.A : color.A;
            color = Color.FromArgb(alpha, rgb.R, rgb.G, rgb.B);
            return true;
        }

        if (field == _opacity)
        {
            if (!TryReadPercent(field.Text, out var percent))
                return false;

            if (percent != OpacityPercent(color.A))
                color = Color.FromArgb((byte)Math.Round(percent * 255d / 100), color.R, color.G, color.B);
            return true;
        }

        var text = field.Text.AsSpan();
        if (text.Length is not (>= 1 and <= 3) || text.IndexOfAnyExceptInRange('0', '9') >= 0
            || !byte.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var channel))
            return false;

        color = Array.IndexOf(_rgb, field) switch
        {
            0 => Color.FromArgb(color.A, channel, color.G, color.B),
            1 => Color.FromArgb(color.A, color.R, channel, color.B),
            _ => Color.FromArgb(color.A, color.R, color.G, channel),
        };
        return true;
    }
    private static bool TryReadPercent(string text, out int percent)
    {
        percent = 0;
        return text is { Length: >= 1 and <= 3 } && text.AsSpan().IndexOfAnyExceptInRange('0', '9') < 0
            && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out percent)
            && percent <= 100;
    }

    private sealed class OpacityTextBox : TextBox
    {
        protected override Type StyleKeyOverride => typeof(TextBox);

        protected override string CoerceText(string value) =>
            string.IsNullOrEmpty(value) || TryReadPercent(value, out _)
                ? base.CoerceText(value)
                : Text;
    }
}
