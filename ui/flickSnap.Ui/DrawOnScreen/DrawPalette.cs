using System;
using System.Collections.Generic;
using Avalonia.Media;

namespace FlickSnap.UI.DrawOnScreen
{
    /// <summary>
    /// The fixed choices the draw-on-screen toolbar offers: eight colours, four sizes and the
    /// drawing tools, with their localisation and icon keys.
    /// </summary>
    public static class DrawPalette
    {
        /// <summary>One size step. <see cref="Stroke"/> is the visible line width in canvas units
        /// (the brush's dot diameter, a shape's outline), <see cref="PreviewDot"/> the diameter of
        /// the dot the size button shows, <see cref="TextSize"/> the text tool's font size.</summary>
        public readonly record struct DrawSize(string Key, double Stroke, double PreviewDot, double TextSize);

        public static IReadOnlyList<Color> Colors { get; } = new[]
        {
            Color.Parse("#DF2828"),
            Color.Parse("#E27F38"),
            Color.Parse("#E2CF38"),
            Color.Parse("#86E238"),
            Color.Parse("#359EC9"),
            Color.Parse("#7855D4"),
            Color.Parse("#F4F4F4"),
            Color.Parse("#1E1E1E"),
        };

        /// <summary>Tooltip keys for <see cref="Colors"/>, index for index.</summary>
        public static IReadOnlyList<string> ColorKeys { get; } = new[]
        {
            "Draw_Color_Red",
            "Draw_Color_Orange",
            "Draw_Color_Yellow",
            "Draw_Color_Green",
            "Draw_Color_Blue",
            "Draw_Color_Purple",
            "Draw_Color_White",
            "Draw_Color_Black",
        };

        public static IReadOnlyList<DrawSize> Sizes { get; } = new[]
        {
            // Each size is 15% bigger than the one before it, in stroke, dot and text alike: close
            // enough that the step between two neighbours reads as a nudge, not a jump.
            new DrawSize("Draw_Size_Thin", 6, 9, 28),
            new DrawSize("Draw_Size_Medium", 6.9, 10.4, 32.2),
            new DrawSize("Draw_Size_Thick", 7.94, 11.9, 37.03),
            new DrawSize("Draw_Size_Huge", 9.13, 13.7, 42.58),
        };

        /// <summary>The tools, in toolbar order. <see cref="ToolType.Eraser"/> lives only here: the
        /// editor never offers it, nor the <see cref="ToolType.Laser"/>, which puts no ink down at
        /// all. <see cref="ToolType.Pointer"/> is the select tool.</summary>
        public static IReadOnlyList<ToolType> Tools { get; } = new[]
        {
            ToolType.Pointer,
            ToolType.Brush,
            ToolType.Arrow,
            ToolType.Line,
            ToolType.Rectangle,
            ToolType.Ellipse,
            ToolType.Text,
            ToolType.Count,
            ToolType.MeasureArea,
            ToolType.Laser,
            ToolType.Eraser,
        };

        public const int DefaultColorIndex = 0;
        public const int DefaultSizeIndex = 0;
        public const ToolType DefaultTool = ToolType.Brush;

        /// <summary>
        /// The canvas LineWidth that makes <paramref name="tool"/> draw <paramref name="size"/>'s
        /// <see cref="DrawSize.Stroke"/> as its visible width.
        /// </summary>
        /// <remarks>
        /// The one knob means different things per graphic. GraphicBrush hands perfect-freehand a
        /// size of GraphicBrush.SizePerLineWidth (3)·LineWidth, and its ink runs from half that at
        /// speed to one and a half times it at rest: the brush takes half the stroke, which puts a
        /// quick line at 0.75·Stroke and a click at 1.5·Stroke, about the weight of the shapes
        /// beside it. Rectangle, ellipse and line stroke their outline with a pen LineWidth wide,
        /// so they take the stroke as is. The arrow's tapered shaft treats LineWidth as its nominal
        /// weight (thinner at the tail, heavier toward the head) and takes it as is too, matching
        /// the mockup, where every shape is outlined at the size's stroke. The step badge rings
        /// itself at 2.2·LineWidth and grows with it, so it takes a third of the stroke.
        /// </remarks>
        public static double LineWidthFor(ToolType tool, DrawSize size) => tool switch
        {
            ToolType.Brush => size.Stroke / 2,
            ToolType.Count => size.Stroke / 3,
            // the ruler's frame is a selection's marching ants, a hairline at every size
            ToolType.MeasureArea => 1,
            _ => size.Stroke,
        };

        /// <summary>
        /// The canvas font size for <paramref name="tool"/> at <paramref name="size"/>. Text takes
        /// <see cref="DrawSize.TextSize"/>; the step badge's circle is 1.7 font sizes across, so it
        /// takes 0.6 of that.
        /// </summary>
        public static double FontSizeFor(ToolType tool, DrawSize size) =>
            tool == ToolType.Count ? size.TextSize * 0.6 : size.TextSize;

        /// <summary>Tooltip key for a tool: <c>Draw_Tool_Brush</c> and so on.</summary>
        public static string ToolKey(ToolType tool) => "Draw_Tool_" + tool;

        /// <summary>Resource key of a tool's icon in Assets/VectorIcons.axaml: <c>IconToolBrush</c>
        /// and so on. Select uses a tailless pointer. The step badge drops the
        /// editor icon's leader arrowhead, which crowded the accelerator hint in the tile's corner, and
        /// the rectangle rounds its corners off for the same reason.</summary>
        public static string ToolIconKey(ToolType tool) => tool switch
        {
            ToolType.Pointer => "IconToolPointerTailless",
            ToolType.Rectangle => "IconToolRectangleRounded",
            ToolType.Count => "IconToolNumericCountPlain",
            _ => "IconTool" + tool,
        };
    }
}
