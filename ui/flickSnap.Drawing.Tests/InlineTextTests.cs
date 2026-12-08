using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FlickSnap.Drawing.Graphics;
using FlickSnap.Drawing.Tools;
using Xunit;

namespace FlickSnap.Drawing.Tests;

public class InlineTextTests
{
    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Control_A_selects_the_active_text_even_when_other_graphics_exist(bool square, bool secondGraphic)
    {
        var canvas = new DrawingCanvas();
        var window = new Window { Width = 1000, Height = 400, Content = canvas };
        window.Show();
        try
        {
            var origin = new Point(20, 20);
            GraphicText text = square ? new GraphicTextSquare(canvas, origin) : new GraphicText(canvas, origin);
            text.Body = "Select this text";
            canvas.GraphicsList.Add(text);
            if (secondGraphic)
                canvas.GraphicsList.Add(new GraphicText(canvas, new Point(20, 100)) { Body = "Other text" });
            text.IsSelected = true;

            canvas.ToolText.CreateTextBox(text, canvas);
            Dispatcher.UIThread.RunJobs();
            var editor = Assert.Single(canvas.Children.OfType<TextBox>());
            editor.SelectionStart = editor.SelectionEnd = editor.CaretIndex = 5;

            window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control);

            Assert.Equal(text.Body, editor.SelectedText);
            Assert.True(editor.IsFocused);
            Assert.Same(text, Assert.Single(canvas.GraphicsList, graphic => graphic.IsSelected));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Toolbar_style_before_typing_and_insertions_between_identical_letters()
    {
        var canvas = new DrawingCanvas { Tool = ToolType.TextSquare };
        var window = new Window { Width = 1000, Height = 400, Content = canvas };
        window.Show();
        try
        {
            canvas.ToggleInlineTextStyle(InlineTextStyle.Italic);
            var text = new GraphicTextSquare(canvas, new Point(20, 20));
            canvas.GraphicsList.Add(text);
            canvas.ToolText.CreateTextBox(text, canvas, newGraphic: true);
            Dispatcher.UIThread.RunJobs();
            var editor = Assert.Single(canvas.Children.OfType<TextBox>());
            window.KeyTextInput("aaa");
            Assert.Equal(InlineTextStyle.Italic, Assert.Single(text.InlineStyles).Style.Value);

            editor.SelectionStart = editor.SelectionEnd = editor.CaretIndex = 1;
            canvas.ToggleInlineTextStyle(InlineTextStyle.Bold);
            window.KeyTextInput("a");
            Assert.Equal("aaaa", text.Body);
            Assert.Equal(new TextStyleRun(1, 1, new TextStyle(InlineTextStyle.Bold | InlineTextStyle.Italic,
                InlineTextStyle.Bold | InlineTextStyle.Italic)), text.InlineStyles[1]);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Formatting_selection_and_new_input_survives_undo_and_save(bool square)
    {
        var canvas = new DrawingCanvas();
        var window = new Window { Width = 1000, Height = 400, Content = canvas };
        window.Show();
        try
        {
            var origin = new Point(20, 20);
            GraphicText text = square ? new GraphicTextSquare(canvas, origin)
                : new GraphicText(canvas, origin);
            text.Body = "one two";
            canvas.GraphicsList.Add(text);
            canvas.AddCommandToHistory(false);
            canvas.ToolText.CreateTextBox(text, canvas);
            Dispatcher.UIThread.RunJobs();
            var editor = Assert.Single(canvas.Children.OfType<TextBox>());
            var presenter = Assert.Single(editor.GetVisualDescendants().OfType<InlineTextPresenter>());

            editor.SelectionStart = 0;
            editor.SelectionEnd = 3;
            canvas.ToggleInlineTextStyle(InlineTextStyle.Bold);
            canvas.ToggleInlineTextStyle(InlineTextStyle.Underline);
            Assert.Equal(InlineTextStyle.Bold | InlineTextStyle.Underline, canvas.ActiveInlineTextStyle);
            Assert.Equal(new TextStyleRun(0, 3,
                new TextStyle(InlineTextStyle.Bold | InlineTextStyle.Underline,
                    InlineTextStyle.Bold | InlineTextStyle.Underline)), Assert.Single(text.InlineStyles));
            Assert.Contains(presenter.TextLayout.TextLines[0].TextRuns,
                run => run.Properties.Typeface.Weight == FontWeight.Bold);
            Assert.Contains(presenter.TextLayout.TextLines[0].TextRuns,
                run => run.Properties.TextDecorations == TextDecorations.Underline);

            editor.SelectionStart = editor.SelectionEnd = editor.CaretIndex = editor.Text.Length;
            canvas.ToggleInlineTextStyle(InlineTextStyle.Italic);
            window.KeyTextInput(" three");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("one two three", text.Body);
            Assert.Equal(new TextStyleRun(7, 6, new TextStyle(InlineTextStyle.Italic, InlineTextStyle.Italic)),
                text.InlineStyles[1]);

            var isMac = System.OperatingSystem.IsMacOS();
            var primary = isMac ? RawInputModifiers.Meta : RawInputModifiers.Control;
            window.KeyPressQwerty(PhysicalKey.Z, primary);
            Assert.Equal("one two", text.Body);
            Assert.Single(text.InlineStyles);
            if (isMac)
                window.KeyPressQwerty(PhysicalKey.Z, primary | RawInputModifiers.Shift);
            else
                window.KeyPressQwerty(PhysicalKey.Y, primary);
            Assert.Equal("one two three", text.Body);
            Assert.Equal(2, text.InlineStyles.Length);

            canvas.CommitTextEdit();
            var bytes = GraphicsSerializer.SerializeToUtf8Bytes(new GraphicBase[] { text });
            var restored = Assert.IsAssignableFrom<GraphicText>(Assert.Single(GraphicsSerializer.DeserializeFromUtf8Bytes(bytes)));
            Assert.Equal(text.Body, restored.Body);
            Assert.Equal(text.InlineStyles, restored.InlineStyles);
            using var exported = canvas.DrawGraphicsToBitmap();
            Assert.NotNull(exported);

            ((System.Windows.Input.ICommand)canvas.CommandUndo).Execute(null);
            var original = Assert.IsAssignableFrom<GraphicText>(Assert.Single(canvas.GraphicsList));
            Assert.Equal("one two", original.Body);
            Assert.Null(original.InlineStyles);
        }
        finally
        {
            window.Close();
        }
    }
}
