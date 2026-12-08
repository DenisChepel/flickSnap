using Avalonia;
using FlickSnap.UI;
using Xunit;

namespace FlickSnap.VideoSDK.Tests;

public class ImageEditorPlacementTests
{
    [Fact]
    public void Normal_window_centers_in_the_monitor_work_area()
    {
        var area = new PixelRect(-1920, 40, 1920, 1040);
        var frame = EditorWindow.FitFrameToWorkArea(area, new PixelSize(800, 600));

        Assert.Equal(new PixelRect(-1360, 260, 800, 600), frame);
    }

    [Fact]
    public void Oversized_frame_fits_inside_the_taskbar_adjusted_area()
    {
        var area = new PixelRect(48, 0, 1872, 1040);
        var frame = EditorWindow.FitFrameToWorkArea(area, new PixelSize(2800, 1500));

        Assert.Equal(area, frame);
    }

    [Theory]
    [InlineData(600, 110, 600, 110)]
    [InlineData(1850, 990, 1120, 440)]
    [InlineData(-400, -110, 48, 0)]
    public void Saved_frame_moves_only_as_far_as_needed_to_fit(int x, int y, int fittedX, int fittedY)
    {
        var area = new PixelRect(48, 0, 1872, 1040);
        var frame = EditorWindow.FitFrameToWorkArea(area, new PixelSize(800, 600), new PixelPoint(x, y));

        Assert.Equal(new PixelRect(fittedX, fittedY, 800, 600), frame);
    }
}
