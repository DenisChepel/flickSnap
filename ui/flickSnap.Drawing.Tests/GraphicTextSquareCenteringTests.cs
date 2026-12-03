using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using FlickSnap.Config;
using FlickSnap.Drawing.Graphics;
using Xunit;

namespace FlickSnap.Drawing.Tests;

/// <summary>
/// A text box sized to its text leaves the same gap around the capitals on both sides and above
/// and below, whatever the font: fonts put different room above the capitals than below the
/// baseline, and their side bearings differ between letters. The video editor's text box is held
/// to the same rule (ItemPlacementTests.Text_box_centers_its_capitals_in_the_box).
/// </summary>
public class GraphicTextSquareCenteringTests
{
    private const int CanvasWidth = 800;
    private const int CanvasHeight = 300;

    [AvaloniaTheory]
    [InlineData("Segoe UI")]
    [InlineData("Arial")]
    [InlineData("Times New Roman")]
    public void Text_box_centers_its_capitals_in_the_box(string font)
    {
        SettingsRoot.Current ??= new SettingsRoot();
        var canvas = new DrawingCanvas { Tool = ToolType.TextSquare };
        var box = new GraphicTextSquare(canvas, new Point(40, 40))
        {
            ObjectColor = Colors.Black,
            Foreground = Colors.White,
            LineWidth = 0,
            FontName = font,
            FontSize = 120,
            Body = "HELH",
        };

        var (left, top, right, bottom) = InkBounds(Render(box));

        Assert.InRange((left - box.Left) - (box.Right - right), -1.5, 1.5);
        Assert.InRange((top - box.Top) - (box.Bottom - bottom), -1.5, 1.5);
    }

    private static byte[] Render(GraphicBase graphic)
    {
        using var rtb = new RenderTargetBitmap(new PixelSize(CanvasWidth, CanvasHeight), new Vector(96, 96));
        using (var ctx = rtb.CreateDrawingContext())
        {
            ctx.FillRectangle(Brushes.Black, new Rect(0, 0, CanvasWidth, CanvasHeight));
            graphic.DrawObject(ctx);
        }

        var px = new byte[CanvasWidth * CanvasHeight * 4];
        var handle = GCHandle.Alloc(px, GCHandleType.Pinned);
        try
        {
            rtb.CopyPixels(new PixelRect(0, 0, CanvasWidth, CanvasHeight), handle.AddrOfPinnedObject(), px.Length, CanvasWidth * 4);
        }
        finally
        {
            handle.Free();
        }

        return px;
    }

    /// <summary>Bounds of the bright text pixels, edges exclusive.</summary>
    private static (double Left, double Top, double Right, double Bottom) InkBounds(byte[] bgra)
    {
        int left = Int32.MaxValue, top = Int32.MaxValue, right = -1, bottom = -1;
        for (int y = 0; y < CanvasHeight; y++)
        {
            for (int x = 0; x < CanvasWidth; x++)
            {
                if (bgra[(y * CanvasWidth + x) * 4 + 1] < 64)
                    continue;

                left = Math.Min(left, x);
                top = Math.Min(top, y);
                right = Math.Max(right, x);
                bottom = Math.Max(bottom, y);
            }
        }

        Assert.True(right >= 0, "nothing was drawn");
        return (left, top, right + 1, bottom + 1);
    }
}
