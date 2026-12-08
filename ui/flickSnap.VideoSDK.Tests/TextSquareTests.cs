using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FlickSnap.UI.VideoEditor;
using FlickSnap.UI.VideoEditor.Inspector;
using FlickSnap.VideoSDK.Composition;
using FlickSnap.VideoSDK.Editing;
using FlickSnap.VideoSDK.Model;
using SkiaSharp;
using Xunit;

namespace FlickSnap.VideoSDK.Tests;

[Collection(HeadlessApp.Collection)]
public class TextSquareTests
{
    private static Project NewProject() => new()
    {
        Output = new OutputSettings { WidthPx = 256, HeightPx = 256, FpsNum = 30, FpsDen = 1, SampleRate = 48000 },
    };

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Inspector_formats_and_copies_selected_caption_text(bool square)
    {
        var session = new EditorSession(NewProject(), null, null);
        var item = square ? session.AddTextSquare(0, TimeSpan.TicksPerSecond, "Start")
            : session.AddText(0, TimeSpan.TicksPerSecond);
        var inspector = new InspectorPanel { DataContext = new SelectedItemViewModel { Session = session } };
        var window = new Window { Width = 480, Height = 720, Content = inspector };
        window.Show();
        try
        {
            session.Select(item.Id);
            Dispatcher.UIThread.RunJobs();
            inspector.FocusText();
            var editor = inspector.FindControl<TextBox>("txtText");
            editor.SelectionStart = editor.SelectionEnd = 1;
            var primary = System.OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
            window.KeyPressQwerty(PhysicalKey.A, primary);
            Assert.Equal(square ? "Start" : "Title", editor.SelectedText);

            var data = new DataTransfer();
            data.Add(DataTransferItem.CreateText("Bold italic under"));
            data.Add(DataTransferItem.Create(DataFormat.CreateBytesPlatformFormat("text/html"),
                Encoding.UTF8.GetBytes("<b>Bold</b> <i>italic</i> <u>under</u>")));
            await window.Clipboard.SetDataAsync(data);
            // Avalonia Headless uses Ctrl for its built-in clipboard gestures on every host.
            window.KeyPressQwerty(PhysicalKey.V, RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();
            var caption = (TextContent)session.SoleSelectedItem.Content;
            Assert.Equal("Bold italic under", caption.Text);
            Assert.Equal(new[]
            {
                new CaptionStyleRun(0, 4, CaptionStyle.Bold),
                new CaptionStyleRun(5, 6, CaptionStyle.Italic),
                new CaptionStyleRun(12, 5, CaptionStyle.Underline),
            }, caption.InlineStyles);

            editor.SelectionStart = 0;
            editor.SelectionEnd = 4;
            var underline = inspector.FindControl<ToggleButton>("captionUnderline");
            var point = underline.TranslatePoint(new Rect(underline.Bounds.Size).Center, window).Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Assert.True(editor.IsFocused);
            Assert.Equal(CaptionStyle.Bold | CaptionStyle.Underline, caption.InlineStyles[0].Style);
            window.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();
            var (copiedText, styles) = await FlickSnap.Drawing.Tools.InlineTextClipboard.ReadAsync(window.Clipboard);
            Assert.Equal("Bold", copiedText);
            Assert.NotNull(styles);
            Assert.Equal(FlickSnap.Drawing.Graphics.InlineTextStyle.Bold | FlickSnap.Drawing.Graphics.InlineTextStyle.Underline,
                Assert.Single(styles).Style.Value);
            window.KeyPressQwerty(PhysicalKey.Z, primary);
            Assert.Equal(CaptionStyle.Bold, caption.InlineStyles[0].Style);
            await window.Clipboard.ClearAsync();
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void Trailing_spaces_do_not_change_the_size_of_the_composed_text_box()
    {
        var caption = new TextContent { Text = "Left", Size = 30, Square = new TextSquareStyle() };
        var initial = FrameComposer.MeasureText(caption);
        caption.Text += new string(' ', 400);
        Assert.Equal(initial, FrameComposer.MeasureText(caption));
    }

    [Fact]
    public void Inspector_edits_survive_undo_redo_and_project_round_trip()
    {
        var session = new EditorSession(NewProject(), null, null);
        var item = session.AddTextSquare(0, TimeSpan.TicksPerSecond, "Text");
        var inspector = new SelectedItemViewModel { Session = session };
        session.Select(item.Id);
        Assert.True(inspector.ShowTextSquare);

        inspector.Text = "Two lines\ninside";
        inspector.FontSize = 18;
        inspector.TextColorHex = "#FFAAFF00";
        Assert.Equal(10, inspector.TextBoxPadding);
        Assert.Equal(0, inspector.TextBoxWidth);
        inspector.TextBoxPadding = 16;
        inspector.TextBoxWidth = 540;
        inspector.TextSquareBackgroundColorHex = "#FF001122";
        inspector.TextSquareBorderColorHex = "#FFFFAA00";
        inspector.TextSquareBorderWidth = 5;
        inspector.TextSquareCornerRadius = 14;

        session.Undo();
        Assert.Equal(0, inspector.TextSquareCornerRadius);
        session.Redo();
        Assert.Equal(14, inspector.TextSquareCornerRadius);

        var loaded = Project.FromJson(session.Project.ToJson());
        var text = Assert.IsType<TextContent>(Assert.Single(loaded.Items).Content);
        Assert.Equal("Two lines\ninside", text.Text);
        Assert.Equal(18, text.Size);
        Assert.Equal("#FFAAFF00", text.Color);
        Assert.Equal(new TextSquareStyle
        {
            Width = 540,
            Padding = 16,
            BackgroundColor = "#FF001122",
            BorderColor = "#FFFFAA00",
            BorderWidth = 5,
            CornerRadius = 14,
        }, text.Square);

        var plain = session.AddText(TimeSpan.TicksPerSecond, TimeSpan.TicksPerSecond);
        session.Select(plain.Id);
        Assert.False(inspector.ShowTextSquare);
        Assert.Null(Assert.IsType<TextContent>(plain.Content).Square);
    }

    [Fact]
    public void Previous_square_style_loads_with_automatic_width_and_default_padding()
    {
        var session = new EditorSession(NewProject(), null, null);
        session.AddTextSquare(0, TimeSpan.TicksPerSecond, "Text");
        var json = JsonNode.Parse(session.Project.ToJson());
        var style = json["Items"][0]["Content"]["Square"].AsObject();
        style.Remove("Width");
        style.Remove("Padding");
        style["MinimumSide"] = 270;
        style["VerticalAlign"] = "Bottom";
        style["BackgroundColor"] = "#FF123456";

        var project = Project.FromJson(json.ToJsonString());
        var text = Assert.IsType<TextContent>(Assert.Single(project.Items).Content);
        Assert.Equal(0, text.Square.Width);
        Assert.Equal(10, text.Square.Padding);
        Assert.Equal("#FF123456", text.Square.BackgroundColor);
        Assert.InRange(FrameComposer.MeasureText(text).Width, 20, 100);
    }

    [Fact]
    public void Text_box_caps_automatic_width_and_only_wraps_between_words()
    {
        const string word = "uninterrupted";
        var text = new TextContent { Size = 24, Square = new TextSquareStyle(), Text = word };
        var singleWord = FrameComposer.MeasureText(text);
        Assert.InRange(singleWord.Width, 50, 899);

        text.Text = string.Join(' ', Enumerable.Repeat($"one {word} two", 40));
        var auto = FrameComposer.MeasureText(text);
        Assert.Equal(900, auto.Width);
        Assert.True(auto.Height > singleWord.Height);
        Assert.Equal((auto.Width / 2, auto.Height / 2), FrameComposer.MeasureText(text, 128, 256));

        text.Square = text.Square with { Width = 1400 };
        var wide = FrameComposer.MeasureText(text);
        Assert.Equal(1400, wide.Width);
        Assert.True(wide.Height < auto.Height);

        text.Square = text.Square with { Width = 1 };
        Assert.Equal(singleWord.Width, FrameComposer.MeasureText(text).Width);
        text.Text = word;
        Assert.Equal(singleWord, FrameComposer.MeasureText(text));
        text.Square = text.Square with { Padding = 20 };
        Assert.Equal((singleWord.Width + 20, singleWord.Height + 20), FrameComposer.MeasureText(text));
    }

    [AvaloniaTheory]
    [InlineData(false, 0)]
    [InlineData(true, 25)]
    public void Preview_side_handle_reflows_text_without_changing_font_and_pins_opposite_top_corner(
        bool fromRight, double rotation)
    {
        const int canvasSize = 256;
        var session = new EditorSession(NewProject(), null, null);
        var item = session.AddTextSquare(0, TimeSpan.TicksPerSecond, "One two three four five");
        var text = (TextContent)item.Content;
        text.Size = 20;
        text.Square = text.Square with { Width = 180 };
        item.Transform = new Transform { Rotation = rotation };
        Assert.True(ItemPlacement.TryResolve(session.Project, item, canvasSize, canvasSize, out var before));

        var gizmo = new TransformGizmoControl
        {
            Session = session,
            CanvasRect = new Rect(0, 0, canvasSize, canvasSize),
            Width = before.W + 2 * TransformGizmoControl.HandlePad + TransformGizmoControl.RotatePad,
            Height = before.H + 2 * TransformGizmoControl.HandlePad,
        };
        gizmo.SetTarget(item.Id, before);
        Canvas.SetLeft(gizmo, before.X - TransformGizmoControl.HandlePad);
        Canvas.SetTop(gizmo, before.Y - TransformGizmoControl.HandlePad);
        var canvas = new Canvas { Children = { gizmo } };
        var window = new Window { Width = canvasSize, Height = canvasSize, Content = canvas };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var fromEdge = fromRight ? before.X + before.W : before.X;
            var (x, y) = GizmoMath.RotateAbout(fromEdge, before.Y + before.H / 2, 128, 128, rotation);
            var distance = fromRight ? -80 : 80;
            var (dx, dy) = GizmoMath.RotateAbout(distance, 0, 0, 0, rotation);
            var start = new Point(x, y);
            var end = new Point(x + dx, y + dy);
            window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
            Assert.True(gizmo.IsDragging);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left, RawInputModifiers.None);

            var updated = Assert.Single(session.Project.Items);
            var updatedText = Assert.IsType<TextContent>(updated.Content);
            Assert.Equal(100, updatedText.Square.Width, 3);
            Assert.Equal(20, updatedText.Size);
            Assert.Equal(1, updated.Transform.Scale);
            Assert.True(ItemPlacement.TryResolve(session.Project, updated, canvasSize, canvasSize, out var after));
            Assert.True(after.H > before.H);

            var (oldX, oldY) = PinnedCorner(before, fromRight, rotation);
            var (newX, newY) = PinnedCorner(after, fromRight, rotation);
            // The gizmo's arranged bounds are rounded to device pixels by Avalonia.
            Assert.InRange(Math.Abs(oldX - newX), 0, 1);
            Assert.InRange(Math.Abs(oldY - newY), 0, 1);

            session.Undo();
            Assert.Equal(180, Assert.IsType<TextContent>(Assert.Single(session.Project.Items).Content).Square.Width);
        }
        finally
        {
            window.Close();
        }
    }

    private static (double X, double Y) PinnedCorner(PlacedItem item, bool fromRight, double rotation) =>
        GizmoMath.RotateAbout(item.X + (fromRight ? 0 : item.W), item.Y, item.X + item.W / 2, item.Y + item.H / 2, rotation);

    [Fact]
    public void Compositor_draws_rounded_fill_border_and_top_left_text()
    {
        var session = new EditorSession(NewProject(), null, null);
        var item = session.AddTextSquare(0, TimeSpan.TicksPerSecond, "Hi");
        var text = (TextContent)item.Content;
        text.Size = 20;
        text.Align = TextAlign.Right; // Older project files may still carry this.
        text.Square = new TextSquareStyle
        {
            Width = 128, BackgroundColor = "#FF0000FF", BorderColor = "#FFFF0000",
            BorderWidth = 6, CornerRadius = 16,
        };

        var (width, height) = FrameComposer.MeasureText(text);
        Assert.Equal(128, width);
        Assert.True(height < width);
        var top = (int)Math.Ceiling(128 - height / 2);
        using var surface = SKSurface.Create(new SKImageInfo(256, 256));
        FrameComposer.Compose(session.Project, 0, null, surface.Canvas, 256, 256);
        using var image = surface.Snapshot();
        using var bitmap = SKBitmap.FromImage(image);
        Assert.Equal(SKColors.Black, bitmap.GetPixel(64, top));
        Assert.Equal(SKColors.Red, bitmap.GetPixel(128, top + 2));
        Assert.Equal(SKColors.Blue, bitmap.GetPixel(128, top + 14));

        var white = (from y in Enumerable.Range(top, (int)height)
                     from x in Enumerable.Range(64, 128)
                     where bitmap.GetPixel(x, y) == SKColors.White
                     select (X: x, Y: y)).ToArray();
        Assert.NotEmpty(white);
        Assert.All(white, pixel =>
        {
            Assert.InRange(pixel.X, 64 + 16, 64 + 40);
            Assert.InRange(pixel.Y, top + 15, top + 39);
        });
    }
}
