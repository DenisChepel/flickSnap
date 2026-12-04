using System.Linq;
using FlickSnap.UI.DrawOnScreen;
using Xunit;

namespace FlickSnap.VideoSDK.Tests
{
    /// <summary>
    /// The draw-on-screen toolbar's presets and tool order.
    /// </summary>
    public class DrawPaletteTests
    {
        [Fact]
        public void Colors_are_the_mockup_swatches_in_order()
        {
            var hex = DrawPalette.Colors.Select(c => $"#{c.R:X2}{c.G:X2}{c.B:X2}").ToArray();
            Assert.Equal(new[] { "#DF2828", "#E27F38", "#E2CF38", "#86E238", "#359EC9", "#7855D4", "#F4F4F4", "#1E1E1E" }, hex);
            Assert.All(DrawPalette.Colors, c => Assert.Equal(255, c.A));
        }

        [Fact]
        public void ColorKeys_match_the_colors()
        {
            Assert.Equal(new[]
            {
                "Draw_Color_Red", "Draw_Color_Orange", "Draw_Color_Yellow", "Draw_Color_Green",
                "Draw_Color_Blue", "Draw_Color_Purple", "Draw_Color_White", "Draw_Color_Black",
            }, DrawPalette.ColorKeys);
        }

        [Fact]
        public void Sizes_table()
        {
            Assert.Equal(new[]
            {
                new DrawPalette.DrawSize("Draw_Size_Thin", 6, 9, 28),
                new DrawPalette.DrawSize("Draw_Size_Medium", 6.9, 10.4, 32.2),
                new DrawPalette.DrawSize("Draw_Size_Thick", 7.94, 11.9, 37.03),
                new DrawPalette.DrawSize("Draw_Size_Huge", 9.13, 13.7, 42.58),
            }, DrawPalette.Sizes);
        }

        [Fact]
        public void Brush_line_width_is_half_the_stroke()
        {
            // GraphicBrush's ink scales from this (see DrawPalette.LineWidthFor); halving keeps a brush line near the shapes' weight
            var widths = DrawPalette.Sizes.Select(s => DrawPalette.LineWidthFor(ToolType.Brush, s)).ToArray();
            Assert.Equal(new[] { 3, 3.45, 3.97, 4.565 }, widths.Select(w => System.Math.Round(w, 6)));
        }

        [Theory]
        [InlineData(ToolType.Arrow)]
        [InlineData(ToolType.Line)]
        [InlineData(ToolType.Rectangle)]
        [InlineData(ToolType.Ellipse)]
        public void Shape_line_width_is_the_stroke(ToolType tool)
        {
            // shapes stroke with a pen LineWidth wide
            var widths = DrawPalette.Sizes.Select(s => DrawPalette.LineWidthFor(tool, s)).ToArray();
            Assert.Equal(DrawPalette.Sizes.Select(size => size.Stroke), widths);
        }

        [Fact]
        public void Count_badge_scales_its_stroke_and_text_with_each_preset()
        {
            // the badge rings at 2.2·LineWidth and is 1.7 font sizes across, so it takes a third of the
            // stroke and 0.6 of the text size.
            var widths = DrawPalette.Sizes.Select(s => DrawPalette.LineWidthFor(ToolType.Count, s)).ToArray();
            Assert.Equal(DrawPalette.Sizes.Select(size => size.Stroke / 3), widths);
            var fonts = DrawPalette.Sizes.Select(s => System.Math.Round(DrawPalette.FontSizeFor(ToolType.Count, s), 6)).ToArray();
            Assert.Equal(new[] { 16.8, 19.32, 22.218, 25.548 }, fonts);
        }

        [Fact]
        public void Text_font_size_is_the_text_size()
        {
            var fonts = DrawPalette.Sizes.Select(s => DrawPalette.FontSizeFor(ToolType.Text, s)).ToArray();
            Assert.Equal(DrawPalette.Sizes.Select(size => size.TextSize), fonts);
        }

        [Fact]
        public void Tools_in_toolbar_order_with_the_laser_between_ruler_and_eraser()
        {
            Assert.Equal(new[]
            {
                ToolType.Pointer, ToolType.Brush, ToolType.Arrow, ToolType.Line, ToolType.Rectangle,
                ToolType.Ellipse, ToolType.Text, ToolType.Count, ToolType.MeasureArea, ToolType.Laser,
                ToolType.Eraser,
            }, DrawPalette.Tools);
        }

        [Fact]
        public void Tool_keys()
        {
            Assert.Equal("Draw_Tool_Brush", DrawPalette.ToolKey(ToolType.Brush));
            Assert.Equal("Draw_Tool_Eraser", DrawPalette.ToolKey(ToolType.Eraser));
            Assert.Equal("Draw_Tool_Laser", DrawPalette.ToolKey(ToolType.Laser));
            Assert.Equal("Draw_Tool_Pointer", DrawPalette.ToolKey(ToolType.Pointer));
            Assert.Equal(
                new[] { "IconToolPointerTailless", "IconToolBrush", "IconToolArrow", "IconToolLine", "IconToolRectangleRounded", "IconToolEllipse", "IconToolText", "IconToolNumericCountPlain", "IconToolMeasureArea", "IconToolLaser", "IconToolEraser" },
                DrawPalette.Tools.Select(DrawPalette.ToolIconKey));
        }

        [Fact]
        public void Defaults()
        {
            Assert.Equal(0, DrawPalette.DefaultColorIndex);
            Assert.Equal(0, DrawPalette.DefaultSizeIndex);
            Assert.Equal(ToolType.Brush, DrawPalette.DefaultTool);
        }
    }
}
