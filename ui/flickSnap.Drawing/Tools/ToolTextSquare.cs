using Avalonia;
using FlickSnap.Drawing.Graphics;

namespace FlickSnap.Drawing.Tools
{
    internal sealed class ToolTextSquare : ToolText
    {
        protected override GraphicText CreateGraphic(DrawingCanvas canvas, Point point) =>
            new GraphicTextSquare(canvas, point);
    }
}
