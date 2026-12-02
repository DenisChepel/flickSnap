using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FlickSnap.UI.VideoEditor.Timeline;
using FlickSnap.VideoSDK.Editing;
using FlickSnap.VideoSDK.Model;
using Xunit;

namespace FlickSnap.VideoSDK.Tests;

[Collection(HeadlessApp.Collection)]
public class TimelineVerticalScrollTests
{
    [AvaloniaTheory]
    [InlineData(1)]
    [InlineData(1.25)]
    public void Eleventh_track_scrolls_with_its_header_and_keeps_the_ruler_aligned(double renderScaling)
    {
        var session = NewSession();
        for (var i = 0; i < 10; i++)
            AddText(session);

        var timeline = new TimelineControl { Session = session, SharedHeight = 760 };
        var preview = new Border();
        var grid = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Children = { preview, timeline } };
        Grid.SetRow(timeline, 1);
        var window = new Window { Width = 760, Height = 760, Content = grid, UseLayoutRounding = true };
        window.SetRenderScaling(renderScaling);
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var scroll = Assert.Single(timeline.GetVisualDescendants().OfType<ScrollViewer>());
            var ruler = Assert.Single(timeline.GetVisualDescendants().OfType<TimelineRuler>());
            var surface = Assert.Single(timeline.GetVisualDescendants().OfType<TimelineSurface>());
            var headers = Assert.Single(timeline.GetVisualDescendants().OfType<TrackHeaderPanel>());
            var horizontalBar = timeline.GetVisualDescendants().OfType<ScrollBar>().Single(bar =>
                bar.Orientation == Orientation.Horizontal && !scroll.IsVisualAncestorOf(bar));
            var verticalBar = timeline.GetVisualDescendants().OfType<ScrollBar>().Single(bar =>
                bar.Orientation == Orientation.Vertical && !scroll.IsVisualAncestorOf(bar));
            timeline.ZoomToFit();
            var initialPreviewHeight = preview.Bounds.Height;
            var initialWidth = surface.Bounds.Width;

            Assert.Equal(10 * TimelineRowLayout.TextRowHeight, scroll.Viewport.Height, 0);
            Assert.Equal(0, scroll.ScrollBarMaximum.Y);
            Assert.False(verticalBar.IsVisible);
            Assert.Equal(initialWidth, ruler.Bounds.Width, 0);
            Assert.Equal(session.DurationTicks, horizontalBar.ViewportSize);
            Assert.False(horizontalBar.IsEnabled);

            var added = AddText(session);
            timeline.RevealItem(added);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(TimelineRowLayout.TextRowHeight, scroll.ScrollBarMaximum.Y, 0);
            Assert.True(verticalBar.IsVisible);
            Assert.Equal(initialPreviewHeight, preview.Bounds.Height, 0);
            Assert.True(surface.Bounds.Width < initialWidth);
            Assert.Equal(surface.Bounds.Width, ruler.Bounds.Width, 0);
            Assert.Equal(surface.Bounds.Width, horizontalBar.Bounds.Width, 0);
            Assert.Equal(session.DurationTicks, horizontalBar.ViewportSize);
            Assert.Equal(0, horizontalBar.Value);
            Assert.False(horizontalBar.IsEnabled);
            var headerStack = Assert.Single(headers.GetVisualChildren().OfType<StackPanel>());
            var lastRow = TimelineRowLayout.Build(session.Project)[^1];
            Assert.Equal(lastRow.Top, headerStack.Children[^1].Bounds.Top, 0);

            var rulerOrigin = ruler.TranslatePoint(default, window);
            var point = scroll.TranslatePoint(new Point(50, 100), window).Value;
            var beforeHeader = headers.TranslatePoint(default, window).Value;
            var beforeSurface = surface.TranslatePoint(default, window).Value;
            var timeViewport = horizontalBar.ViewportSize;
            window.MouseWheel(point, new Vector(0, -1), RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            Assert.True(scroll.Offset.Y > 0);
            Assert.Equal(scroll.Offset.Y, verticalBar.Value);
            Assert.Equal(beforeHeader.Y - scroll.Offset.Y, headers.TranslatePoint(default, window).Value.Y, 0);
            Assert.Equal(beforeSurface.Y - scroll.Offset.Y, surface.TranslatePoint(default, window).Value.Y, 0);
            Assert.Equal(rulerOrigin, ruler.TranslatePoint(default, window));
            Assert.Equal(timeViewport, horizontalBar.ViewportSize);

            var bottomRow = TimelineRowLayout.Build(session.Project)[^1];
            var bottomClip = session.Project.Items.Single(item => item.TrackId == bottomRow.TrackId);
            var clipPoint = surface.TranslatePoint(new Point(180, bottomRow.Top + bottomRow.Height / 2), window).Value;
            window.MouseDown(clipPoint, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(clipPoint, MouseButton.Left, RawInputModifiers.None);
            Assert.Equal(bottomClip.Id, Assert.Single(session.SelectedItemIds));

            window.MouseWheel(point, new Vector(0, 1), RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();
            Assert.True(horizontalBar.ViewportSize < timeViewport);
            Assert.True(horizontalBar.IsEnabled);
            var zoom = horizontalBar.ViewportSize / surface.Bounds.Width;

            var thumb = Assert.Single(verticalBar.GetVisualDescendants().OfType<Thumb>());
            var center = thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2), window).Value;
            var top = center - new Vector(0, 80);
            window.MouseDown(center, MouseButton.Left, RawInputModifiers.None);
            window.MouseMove(top, RawInputModifiers.LeftMouseButton);
            window.MouseUp(top, MouseButton.Left, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, scroll.Offset.Y, 0);

            timeline.RevealItem(bottomClip);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(scroll.ScrollBarMaximum.Y, scroll.Offset.Y, 0);

            Assert.True(session.DeleteTrack(added.TrackId));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, scroll.Offset.Y);
            Assert.Equal(0, scroll.ScrollBarMaximum.Y);
            Assert.False(verticalBar.IsVisible);
            Assert.Equal(initialWidth, surface.Bounds.Width, 0);
            Assert.Equal(initialWidth, ruler.Bounds.Width, 0);
            Assert.Equal(zoom, horizontalBar.ViewportSize / surface.Bounds.Width, 2);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Short_windows_keep_space_for_preview_before_ten_tracks()
    {
        var session = NewSession();
        for (var i = 0; i < 8; i++)
            AddText(session);

        var timeline = new TimelineControl { Session = session, SharedHeight = 320 };
        var preview = new Border();
        var grid = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Children = { preview, timeline } };
        Grid.SetRow(timeline, 1);
        var window = new Window { Width = 760, Height = 320, Content = grid };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var scroll = Assert.Single(timeline.GetVisualDescendants().OfType<ScrollViewer>());
            Assert.True(scroll.ScrollBarMaximum.Y > 0);
            Assert.InRange(timeline.Bounds.Height, 1, 161);
            Assert.True(preview.Bounds.Height >= 159);

            window.Height = 760;
            timeline.SharedHeight = 760;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, scroll.ScrollBarMaximum.Y);
            Assert.Equal(8 * TimelineRowLayout.TextRowHeight, scroll.Viewport.Height, 0);
        }
        finally
        {
            window.Close();
        }
    }

    private static EditorSession NewSession() => new(new Project
    {
        Output = new OutputSettings { WidthPx = 1280, HeightPx = 720, FpsNum = 30, FpsDen = 1, SampleRate = 48000 },
    }, null, null);

    private static Item AddText(EditorSession session) => session.AddText(0, TimeSpan.FromMinutes(1).Ticks);
}
