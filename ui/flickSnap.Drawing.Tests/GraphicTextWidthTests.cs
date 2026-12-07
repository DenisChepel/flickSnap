using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FlickSnap.Config;
using FlickSnap.Drawing.Graphics;
using Xunit;

namespace FlickSnap.Drawing.Tests;

public class GraphicTextWidthTests
{
    [AvaloniaFact]
    public void Automatic_text_box_keeps_the_caret_on_the_line_after_a_space()
    {
        SettingsRoot.Current ??= new SettingsRoot();
        var canvas = new DrawingCanvas { Tool = ToolType.TextSquare };
        var window = new Window { Width = 1200, Height = 600, Content = canvas };
        window.Show();
        try
        {
            var box = new GraphicTextSquare(canvas, new Point(20, 20)) { Body = "Short" };
            canvas.GraphicsList.Add(box);
            canvas.ToolText.CreateTextBox(box, canvas);
            Dispatcher.UIThread.RunJobs();
            var editor = Assert.Single(canvas.Children.OfType<TextBox>());
            var presenter = Assert.Single(editor.GetVisualDescendants().OfType<TextPresenter>());

            editor.SelectionStart = editor.SelectionEnd = editor.CaretIndex = editor.Text.Length;
            var lineTop = presenter.TextLayout.HitTestTextPosition(editor.CaretIndex).Y;
            window.KeyTextInput(" ");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Short ", editor.Text);
            Assert.Equal(lineTop, presenter.TextLayout.HitTestTextPosition(editor.CaretIndex).Y);
            Assert.True(presenter.TextLayout.WidthIncludingTrailingWhitespace <= editor.Bounds.Width);

            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
            window.KeyTextInput("Another line");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, presenter.TextLayout.TextLines.Count);

            editor.Text = string.Join(' ', Enumerable.Repeat("text wraps at a word boundary", 80));
            Dispatcher.UIThread.RunJobs();
            Assert.True(presenter.TextLayout.TextLines.Count > 2);
            Assert.InRange(editor.Bounds.Width, 1, GraphicText.DefaultBoxWidth - box.Padding * 2);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Pasted_text_wraps_at_the_default_width_in_edit_mode_and_after_commit()
    {
        SettingsRoot.Current ??= new SettingsRoot();
        var canvas = new DrawingCanvas { IsOverlayMode = true, Tool = ToolType.Text };
        var window = new Window { Width = 1200, Height = 600, Content = canvas };
        window.Show();
        try
        {
            var graphic = new GraphicText(canvas, new Point(20, 20)) { Body = "Short text" };
            canvas.GraphicsList.Add(graphic);
            var singleLineHeight = graphic.Bottom - graphic.Top;

            canvas.ToolText.CreateTextBox(graphic, canvas);
            Dispatcher.UIThread.RunJobs();
            var editor = Assert.Single(canvas.Children.OfType<TextBox>());
            editor.Text = string.Join(' ', Enumerable.Repeat("text wraps at a word boundary", 80));
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(TextWrapping.Wrap, editor.TextWrapping);
            Assert.InRange(editor.Bounds.Width, 1, GraphicText.DefaultBoxWidth - graphic.Padding * 2);
            canvas.CommitTextEdit();
            Assert.False(graphic.Editing);
            Assert.InRange(graphic.Right - graphic.Left, 1, GraphicText.DefaultBoxWidth);
            Assert.True(graphic.Bottom - graphic.Top > singleLineHeight);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Text_box_caps_automatic_width_reflows_on_drag_and_preserves_the_longest_word()
    {
        SettingsRoot.Current ??= new SettingsRoot();
        var canvas = new DrawingCanvas { Tool = ToolType.TextSquare };
        const string longest = "uninterrupted";
        var box = new GraphicTextSquare(canvas, new Point(20, 30))
        {
            Body = string.Join(' ', Enumerable.Repeat($"one {longest} two", 30)),
        };
        var singleWord = new GraphicTextSquare(canvas, new Point()) { Body = longest };
        Assert.Equal(10, box.TextBoxPadding);
        Assert.Equal(900, box.Right - box.Left, 6);
        var wrappedHeight = box.Bottom - box.Top;

        box.MoveHandleTo(new Point(box.Left + 1200, box.Top), 3);
        Assert.Equal(1200, box.Right - box.Left, 6);
        Assert.True(box.Bottom - box.Top < wrappedHeight);

        var right = box.Right;
        box.MoveHandleTo(new Point(right - 1, box.Top), 2);
        Assert.Equal(right, box.Right, 6);
        Assert.Equal(singleWord.Right - singleWord.Left, box.Right - box.Left, 6);
        var height = box.Bottom - box.Top;
        box.Body = longest;
        Assert.Equal(singleWord.Bottom - singleWord.Top, box.Bottom - box.Top, 6);
        Assert.True(box.Bottom - box.Top < height);
    }

    [AvaloniaTheory]
    [InlineData(2)]
    [InlineData(3)]
    public void Side_handle_respects_the_widest_word_keeps_its_opposite_edge_and_saves_width(int handle)
    {
        const string word = "uninterrupted";
        var text = new GraphicText(Colors.Transparent, 1, new Point(100, 100), 25, $"one {word} two three");
        var wordOnly = new GraphicText(Colors.Transparent, 1, new Point(), body: word);
        var fromLeft = handle == 2;
        Point Anchor() => text.ApplyRotation(new Point(fromLeft ? text.Right : text.Left, text.Top));
        var anchor = Anchor();

        text.MoveHandleTo(anchor, handle);
        Assert.Equal(Math.Ceiling(wordOnly.Right - wordOnly.Left), text.Right - text.Left, 6);
        Assert.Equal(anchor.X, Anchor().X, 6);
        Assert.Equal(anchor.Y, Anchor().Y, 6);
        var narrowHeight = text.Bottom - text.Top;

        var targetX = fromLeft ? text.Right - 1100 : text.Left + 1100;
        text.MoveHandleTo(text.ApplyRotation(new Point(targetX, text.Top)), handle);
        Assert.Equal(1100, text.Right - text.Left, 6);
        Assert.True(text.Bottom - text.Top < narrowHeight);

        var saved = GraphicsSerializer.SerializeToUtf8Bytes(new GraphicBase[] { text });
        var restored = Assert.IsType<GraphicText>(Assert.Single(GraphicsSerializer.DeserializeFromUtf8Bytes(saved)));
        restored.Normalize();
        Assert.Equal(1100, restored.Right - restored.Left, 6);
    }
}
