using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using FlickSnap.UI.VideoEditor;
using FlickSnap.VideoSDK.Editing;
using FlickSnap.VideoSDK.Model;
using Xunit;

namespace FlickSnap.VideoSDK.Tests;

[Collection(HeadlessApp.Collection)]
public class VideoPreviewZoomTests
{
    [AvaloniaFact]
    public void Space_pan_moves_the_fitted_preview_and_stops_when_space_is_released()
    {
        var preview = new VideoPreviewControl();
        preview.SetVideo(new Size(1600, 900));
        var window = new Window { Width = 800, Height = 600, Content = preview };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var before = preview.VideoRect;
            var zoom = preview.ZoomScale;
            var start = new Point(400, 300);
            window.MouseMove(start);
            Assert.True(preview.IsPointerOver);

            var normalCursor = preview.Cursor;
            using var resizeCursor = new Cursor(StandardCursorType.SizeWestEast);
            preview.Gizmo.Cursor = resizeCursor;
            preview.SetSpacePanMode(true);
            Assert.Equal(StandardCursorType.SizeAll.ToString(), preview.Cursor.ToString());
            Assert.Same(preview.Cursor, preview.Gizmo.Cursor);

            preview.SetSpacePanMode(false);
            Assert.Same(normalCursor, preview.Cursor);
            Assert.Same(resizeCursor, preview.Gizmo.Cursor);

            preview.SetSpacePanMode(true);
            window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
            var firstMove = start + new Vector(80, 45);
            window.MouseMove(firstMove, RawInputModifiers.LeftMouseButton);
            Dispatcher.UIThread.RunJobs();
            var moved = preview.VideoRect;
            Assert.Equal(before.X + 80, moved.X);
            Assert.Equal(before.Y + 45, moved.Y);
            Assert.Equal(zoom, preview.ZoomScale);
            Assert.Equal(moved, preview.Gizmo.CanvasRect);

            preview.SetSpacePanMode(false);
            var nextMove = firstMove + new Vector(30, 30);
            window.MouseMove(nextMove, RawInputModifiers.LeftMouseButton);
            window.MouseUp(nextMove, MouseButton.Left, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(moved, preview.VideoRect);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(1)]
    [InlineData(1.25)]
    public void Control_wheel_zooms_around_pointer_and_keeps_the_edit_overlays_aligned(double scaling)
    {
        var project = new Project
        {
            Output = new OutputSettings { WidthPx = 1600, HeightPx = 900, FpsNum = 30, FpsDen = 1, SampleRate = 48000 },
        };
        var session = new EditorSession(project, null, null);
        var box = session.AddTextSquare(0, TimeSpan.TicksPerSecond, "Preview");
        session.Select(box.Id);
        var before = project.ToJson();

        var preview = new VideoPreviewControl { Session = session };
        preview.SetVideo(new Size(1600, 900));
        var window = new Window { Width = 800, Height = 600, Content = preview };
        window.SetRenderScaling(scaling);
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var fitted = preview.VideoRect;
            var fittedZoom = preview.ZoomScale;
            var pointer = new Point(470, 300);
            var frameX = (pointer.X - fitted.X) / fitted.Width;
            var frameY = (pointer.Y - fitted.Y) / fitted.Height;

            window.MouseWheel(pointer, new Vector(0, 1), RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(fitted, preview.VideoRect);

            window.MouseWheel(pointer, new Vector(0, 1), RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();
            var zoomed = preview.VideoRect;
            Assert.Equal(fittedZoom * 1.25, preview.ZoomScale, 6);
            Assert.True(zoomed.Width > preview.Bounds.Width);
            Assert.Equal(zoomed, preview.Gizmo.CanvasRect);
            Assert.Equal(zoomed, preview.CropDraw.CanvasRect);
            Assert.InRange(Math.Abs(zoomed.X + frameX * zoomed.Width - pointer.X), 0, 1);
            Assert.InRange(Math.Abs(zoomed.Y + frameY * zoomed.Height - pointer.Y), 0, 1);

            window.MouseWheel(pointer, new Vector(0, -1), RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(fitted, preview.VideoRect);

            window.MouseWheel(pointer, new Vector(0, -1), RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(fittedZoom / 1.25, preview.ZoomScale, 6);
            Assert.True(preview.VideoRect.Width < fitted.Width);

            preview.FitToWindow = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(fitted, preview.VideoRect);
            Assert.Equal(fittedZoom, preview.ZoomScale, 6);
            window.MouseWheel(pointer, new Vector(0, 2), RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();
            var beforePan = preview.VideoRect;
            var zoomBeforePan = preview.ZoomScale;
            window.MouseWheel(pointer, new Vector(0, 1), RawInputModifiers.Shift);
            Dispatcher.UIThread.RunJobs();
            var afterHorizontal = preview.VideoRect;
            Assert.True(afterHorizontal.X > beforePan.X);
            Assert.Equal(beforePan.Y, afterHorizontal.Y);

            window.MouseWheel(pointer, new Vector(0, 1), RawInputModifiers.Alt);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(afterHorizontal.X, preview.VideoRect.X);
            Assert.True(preview.VideoRect.Y > afterHorizontal.Y);
            Assert.Equal(zoomBeforePan, preview.ZoomScale);
            Assert.Equal(preview.VideoRect, preview.Gizmo.CanvasRect);
            Assert.Equal(before, session.Project.ToJson());
            Assert.Equal(box.Id, Assert.Single(session.SelectedItemIds));
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>The 100% button: one video pixel per device pixel, centred, whatever the window
    /// size, Fit setting or display scaling — the one zoom at which the preview resamples nothing.</summary>
    [AvaloniaTheory]
    [InlineData(1, false, 800, 600)]   // frame larger than the window: overflows, centred
    [InlineData(1, true, 800, 600)]    // Fit on: still exactly 100%
    [InlineData(1.25, false, 800, 600)]
    [InlineData(1, true, 2400, 1400)]  // window larger than the frame with Fit on (upscaled baseline)
    public void Actual_size_shows_one_video_pixel_per_device_pixel(double scaling, bool fit, double width, double height)
    {
        var preview = new VideoPreviewControl { FitToWindow = fit };
        preview.SetVideo(new Size(1600, 900));
        var window = new Window { Width = width, Height = height, Content = preview };
        window.SetRenderScaling(scaling);
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            preview.ShowActualSize();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(1.0, preview.ZoomScale, 9);
            var rect = preview.VideoRect;
            Assert.Equal(1600 / scaling, rect.Width, 6);
            Assert.Equal(900 / scaling, rect.Height, 6);
            // centred, on whole device pixels
            Assert.True(Math.Abs(rect.Center.X - preview.Bounds.Width / 2) <= 1);
            Assert.True(Math.Abs(rect.Center.Y - preview.Bounds.Height / 2) <= 1);
            Assert.Equal(Math.Round(rect.X * scaling), rect.X * scaling, 6);
            Assert.Equal(Math.Round(rect.Y * scaling), rect.Y * scaling, 6);
        }
        finally
        {
            window.Close();
        }
    }
}
