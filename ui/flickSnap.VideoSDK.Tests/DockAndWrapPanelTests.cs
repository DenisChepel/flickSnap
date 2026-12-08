using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using FlickSnap.UI.Controls;
using Xunit;

namespace FlickSnap.VideoSDK.Tests;

[Collection(HeadlessApp.Collection)]
public class DockAndWrapPanelTests
{
    [AvaloniaTheory]
    [InlineData(120, 32, 0)]
    [InlineData(80, 68, 36)]
    public void Line_spacing_only_adds_space_between_wrapped_rows(
        double width, double expectedHeight, double thirdTop)
    {
        var third = new Border { Width = 40, Height = 32 };
        var panel = new DockAndWrapPanel
        {
            ItemHeight = 32,
            LineSpacing = 4,
            Children =
            {
                new Border { Width = 40, Height = 32 },
                new Border { Width = 40, Height = 32 },
                third,
            },
        };

        panel.Measure(new Size(width, double.PositiveInfinity));
        Assert.Equal(expectedHeight, panel.DesiredSize.Height);
        panel.Arrange(new Rect(0, 0, width, expectedHeight));
        Assert.Equal(thirdTop, third.Bounds.Top);
    }
}
