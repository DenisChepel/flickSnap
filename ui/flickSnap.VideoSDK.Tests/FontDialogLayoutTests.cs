using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using FlickSnap.UI.Dialogs;
using Xunit;

namespace FlickSnap.VideoSDK.Tests;

[Collection(HeadlessApp.Collection)]
public class FontDialogLayoutTests
{
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void Font_search_and_list_fill_the_dialog_width(bool familyOnly)
    {
        var dialog = familyOnly
            ? new FontDialog("Inter", familyOnly: true)
            : new FontDialog("Inter", 24, FontStyle.Normal, FontWeight.Normal, showStyle: false);
        dialog.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var content = Assert.IsType<Grid>(dialog.Content);
            var filter = dialog.FindControl<TextBox>("FilterBox");
            var fonts = dialog.FindControl<ListBox>("FontList");
            var sizePanel = dialog.FindControl<StackPanel>("SizeStylePanel");

            Assert.Equal(400, dialog.Width);
            Assert.Equal(content.Bounds.Width, filter.Bounds.Width);
            Assert.Equal(content.Bounds.Width, fonts.Bounds.Width);
            Assert.Equal(!familyOnly, sizePanel.IsVisible);
            if (!familyOnly)
                Assert.True(sizePanel.Bounds.Top > fonts.Bounds.Bottom);
        }
        finally
        {
            dialog.Close();
        }
    }
}
