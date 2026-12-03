using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using FlickSnap.VideoSDK.Model;

namespace FlickSnap.VideoSDK.Editing;

/// <summary>The kinds of item a saved style can seed. Persisted by name: append, never rename.</summary>
public enum ItemStyleKind
{
    Text,
    TextBox,
    Shape,
    Obscure,
}

/// <summary>
/// How an item looks, apart from what it says and where it sits: what "use this style for new
/// text boxes" saves and <see cref="EditorSession"/> applies to the next item of the same kind.
///
/// <para>Only look is kept, the entry and exit animations included: a text's words, a box's set
/// width, a shape's kind and line geometry, placement and timing are not. Sizes in output pixels (font size, padding, border, stroke,
/// corner radius, obscure strength) are stored with the output height they were saved at and
/// scaled to the project they are applied in, so a style saved in a 1080p project looks the same
/// in a 4K one. The surround and the opacity are part of the look and are kept as they are.</para>
/// </summary>
public sealed class ItemStyle
{
    public ItemStyleKind Kind { get; set; }

    /// <summary>The output height <see cref="Content"/>'s pixel sizes were saved at.</summary>
    public double ReferenceHeightPx { get; set; }

    /// <summary>A content of the kind's type holding only look fields.</summary>
    public ItemContent Content { get; set; }

    public Surround Surround { get; set; }

    public double Opacity { get; set; } = 1;

    /// <summary>The animation the item appears with; null for none. Its length is kept as saved:
    /// the composer shortens it on an item too short to hold it.</summary>
    public Transition Entry { get; set; }

    /// <summary>The animation the item disappears with; null for none.</summary>
    public Transition Exit { get; set; }

    /// <summary>The style kind <paramref name="item"/> would save as, or null when it has none.</summary>
    public static ItemStyleKind? KindOf(Item item) => item?.Content switch
    {
        TextContent { Square: not null } => ItemStyleKind.TextBox,
        TextContent => ItemStyleKind.Text,
        ShapeContent => ItemStyleKind.Shape,
        ObscureContent => ItemStyleKind.Obscure,
        _ => null,
    };

    /// <summary>The look of <paramref name="item"/> in a project of <paramref name="output"/>, or
    /// null for an item kind without a saved style.</summary>
    public static ItemStyle Capture(Item item, OutputSettings output)
    {
        if (KindOf(item) is not { } kind)
            return null;

        ItemContent content = item.Content switch
        {
            TextContent text => new TextContent
            {
                Font = text.Font,
                Size = text.Size,
                Color = text.Color,
                Align = text.Align,
                Square = text.Square is { } square ? square with { Width = 0 } : null,
            },
            ShapeContent shape => new ShapeContent
            {
                StrokeColor = shape.StrokeColor,
                StrokeWidth = shape.StrokeWidth,
                Dash = shape.Dash,
                Fill = shape.Fill,
                FillColor = shape.FillColor,
                CornerRadius = shape.CornerRadius,
                PolygonSides = shape.PolygonSides,
                StarPoints = shape.StarPoints,
                StarInnerRatio = shape.StarInnerRatio,
            },
            ObscureContent obscure => new ObscureContent { Kind = obscure.Kind, Strength = obscure.Strength },
            _ => null,
        };

        return new ItemStyle
        {
            Kind = kind,
            ReferenceHeightPx = output?.HeightPx ?? 0,
            Content = content,
            Surround = item.Surround?.Clone(),
            Opacity = item.Transform?.Opacity ?? 1,
            Entry = item.Entry?.Clone(),
            Exit = item.Exit?.Clone(),
        };
    }

    /// <summary>Gives <paramref name="item"/> this look, scaled to <paramref name="output"/>.
    /// Nothing happens when the item is not of this style's kind.</summary>
    public void ApplyTo(Item item, OutputSettings output)
    {
        if (item == null || KindOf(item) != Kind)
            return;

        var scale = ReferenceHeightPx > 0 && output is { HeightPx: > 0 } ? output.HeightPx / ReferenceHeightPx : 1;
        double Px(double value, double min, double max) => Math.Clamp(value * scale, min, max);

        switch (item.Content, Content)
        {
            case (TextContent text, TextContent style):
                text.Font = style.Font;
                if (style.Size > 0)
                    text.Size = style.Size * scale;
                text.Color = style.Color ?? text.Color;
                text.Align = style.Align;
                if (text.Square != null && style.Square is { } square)
                {
                    text.Square = square with
                    {
                        Width = 0,
                        Padding = Px(square.Padding, 0, double.MaxValue),
                        BorderWidth = Px(square.BorderWidth, 0, TextSquareStyle.MaxBorderWidth),
                        CornerRadius = Px(square.CornerRadius, 0, TextSquareStyle.MaxCornerRadius),
                    };
                }
                break;

            case (ShapeContent shape, ShapeContent style):
                shape.StrokeColor = style.StrokeColor ?? shape.StrokeColor;
                shape.StrokeWidth = Px(style.StrokeWidth,
                    shape.IsLine ? ShapeContent.MinLineStrokeWidth : ShapeContent.MinStrokeWidth, ShapeContent.MaxStrokeWidth);
                shape.Dash = style.Dash;
                shape.Fill = style.Fill;
                shape.FillColor = style.FillColor ?? shape.FillColor;
                shape.CornerRadius = Px(style.CornerRadius, ShapeContent.MinCornerRadius, ShapeContent.MaxCornerRadius);
                shape.PolygonSides = Math.Clamp(style.PolygonSides, ShapeContent.MinPolygonSides, ShapeContent.MaxPolygonSides);
                shape.StarPoints = Math.Clamp(style.StarPoints, ShapeContent.MinStarPoints, ShapeContent.MaxStarPoints);
                shape.StarInnerRatio = Math.Clamp(style.StarInnerRatio, ShapeContent.MinStarInnerRatio, ShapeContent.MaxStarInnerRatio);
                break;

            case (ObscureContent obscure, ObscureContent style):
                obscure.Kind = style.Kind;
                obscure.Strength = Px(style.Strength, ObscureContent.MinStrength, ObscureContent.MaxStrength);
                break;
        }

        item.Surround = Surround?.Clone();
        item.Transform ??= new Transform();
        item.Transform.Opacity = Math.Clamp(Opacity, 0, 1);
        item.Entry = Entry?.Clone();
        item.Exit = Exit?.Clone();
    }

    public string ToJson() => JsonSerializer.Serialize(this, ItemStyleJsonContext.Default.ItemStyle);

    /// <summary>The style in <paramref name="json"/>, or null when it is missing or unreadable
    /// (a settings file from a newer build, or one edited by hand).</summary>
    public static ItemStyle FromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            var style = JsonSerializer.Deserialize(json, ItemStyleJsonContext.Default.ItemStyle);
            return style?.Content != null ? style : null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }
}

/// <summary>Source-generated (de)serialization for <see cref="ItemStyle"/>, with the project
/// file's conventions (enums as strings, nulls omitted).</summary>
[JsonSourceGenerationOptions(
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ItemStyle))]
internal partial class ItemStyleJsonContext : JsonSerializerContext { }
