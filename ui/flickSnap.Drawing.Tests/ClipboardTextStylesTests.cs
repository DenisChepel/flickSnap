using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using FlickSnap.Drawing.Graphics;
using FlickSnap.Drawing.Tools;
using Xunit;

namespace FlickSnap.Drawing.Tests;

public class ClipboardTextStylesTests
{
    [Fact]
    public void Reads_only_the_utf8_fragment_and_keeps_inherited_and_nested_styles()
    {
        const string header = "Version:1.0\r\nStartFragment:{0:D10}\r\nEndFragment:{1:D10}\r\n";
        const string before = "<html><body><b>вне <!--StartFragment-->";
        const string fragment = "Жирный <em>оба</em></b><br><span style='text-decoration-line: underline'>A&amp;B</span>";
        var start = Encoding.UTF8.GetByteCount(string.Format(header, 0, 0) + before);
        var end = start + Encoding.UTF8.GetByteCount(fragment);
        var html = string.Format(header, start, end) + before + fragment + "<!--EndFragment-->ignored</body></html>";
        const string plain = "Жирный оба\r\nA&B";

        var runs = ClipboardTextStyles.Read(Encoding.UTF8.GetBytes(html), plain);
        var styles = TextStyleRuns.Expand(runs, plain.Length);
        Assert.All(styles[..6], style => Assert.Equal(InlineTextStyle.Bold, style.Value));
        Assert.All(styles[7..10], style => Assert.Equal(InlineTextStyle.Bold | InlineTextStyle.Italic, style.Value));
        Assert.All(styles[12..], style => Assert.Equal(InlineTextStyle.Underline, style.Value));
    }

    [Theory]
    [InlineData("<b>something else</b>", "plain text")]
    [InlineData("<head><title>different</title></head><b>styled</b>", "differentstyled")]
    public void Mismatched_html_keeps_the_plain_clipboard_fallback(string html, string text) =>
        Assert.Null(ClipboardTextStyles.Read(Encoding.UTF8.GetBytes(html), text));

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Paste_replaces_the_selection_and_can_be_undone_in_one_step(bool withHtml)
    {
        var canvas = new DrawingCanvas();
        var window = new Window { Width = 900, Height = 400, Content = canvas };
        window.Show();
        try
        {
            const string initial = "Keep old text";
            var graphic = new GraphicTextSquare(canvas, new Point(20, 20)) { Body = initial };
            canvas.GraphicsList.Add(graphic);
            canvas.ToolText.CreateTextBox(graphic, canvas);
            Dispatcher.UIThread.RunJobs();
            var editor = Assert.Single(canvas.Children.OfType<TextBox>());
            editor.SelectionStart = 5;
            editor.SelectionEnd = 8;

            var data = new DataTransfer();
            data.Add(DataTransferItem.CreateText("B I U"));
            if (withHtml)
                data.Add(DataTransferItem.Create(DataFormat.CreateBytesPlatformFormat("text/html"),
                    Encoding.UTF8.GetBytes("<strong>B</strong> <i>I</i> <u>U</u>")));
            await window.Clipboard.SetDataAsync(data).ConfigureAwait(true);
            window.KeyPressQwerty(PhysicalKey.V, RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Keep B I U text", graphic.Body);
            var styles = TextStyleRuns.Expand(graphic.InlineStyles, graphic.Body.Length);
            Assert.Equal(withHtml ? InlineTextStyle.Bold : InlineTextStyle.None, styles[5].Value);
            Assert.Equal(withHtml ? InlineTextStyle.Italic : InlineTextStyle.None, styles[7].Value);
            Assert.Equal(withHtml ? InlineTextStyle.Underline : InlineTextStyle.None, styles[9].Value);
            Assert.Equal(10, editor.CaretIndex);

            var undoModifier = System.OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
            window.KeyPressQwerty(PhysicalKey.Z, undoModifier);
            Assert.Equal(initial, graphic.Body);
            Assert.Null(graphic.InlineStyles);
            await window.Clipboard.ClearAsync().ConfigureAwait(true);
        }
        finally
        {
            window.Close();
        }
    }
}
