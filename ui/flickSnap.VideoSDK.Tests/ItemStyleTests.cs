using System;
using System.Collections.Generic;
using FlickSnap.Config;
using FlickSnap.UI.VideoEditor;
using FlickSnap.UI.VideoEditor.Inspector;
using FlickSnap.VideoSDK.Editing;
using FlickSnap.VideoSDK.Model;
using Xunit;

namespace FlickSnap.VideoSDK.Tests;

/// <summary>
/// "Use this style for new …": the look saved from one item seeds the next item of its kind,
/// scaled to the project it is added in, and never its words, box width or placement.
/// </summary>
[Collection(HeadlessApp.Collection)]
public class ItemStyleTests
{
    private const long Sec = TimeSpan.TicksPerSecond;

    private static Project NewProject(int height = 1080) => new()
    {
        Output = new OutputSettings { WidthPx = height * 16 / 9, HeightPx = height, FpsNum = 30, FpsDen = 1, SampleRate = 48000 },
    };

    private static ItemStyle TextBoxStyle() => new()
    {
        Kind = ItemStyleKind.TextBox,
        ReferenceHeightPx = 1080,
        Content = new TextContent
        {
            Font = "Arial",
            Size = 60,
            Color = "#FF112233",
            Align = TextAlign.Left,
            Square = new TextSquareStyle(padding: 20)
            {
                Width = 700,
                BackgroundColor = "#FFAABBCC",
                BorderColor = "#FF00FF00",
                BorderWidth = 4,
                CornerRadius = 12,
            },
        },
        Surround = new Surround { Kind = SurroundKind.Glow, Color = 0xC0FFFFFF, Size = 0.05, Distance = 0 },
        Opacity = 0.8,
        Entry = new Transition { Kind = TransitionKind.SlideUp, DurationTicks = Sec / 2, Easing = TransitionEasing.CubicOut },
        Exit = new Transition { Kind = TransitionKind.Fade, DurationTicks = Sec / 4 },
    };

    [Fact]
    public void A_new_text_box_takes_the_saved_look_scaled_to_the_project_but_keeps_its_words()
    {
        var style = ItemStyle.FromJson(TextBoxStyle().ToJson());
        Assert.NotNull(style);

        var session = new EditorSession(NewProject(2160), null, null)
        {
            NewItemStyle = kind => kind == ItemStyleKind.TextBox ? style : null,
        };
        var item = session.AddTextSquare(0, Sec, "Typed here");
        var text = Assert.IsType<TextContent>(item.Content);

        Assert.Equal("Typed here", text.Text);
        Assert.Equal("Arial", text.Font);
        Assert.Equal(120, text.Size);
        Assert.Equal("#FF112233", text.Color);
        Assert.Equal(new TextSquareStyle(padding: 40)
        {
            Width = 0,
            BackgroundColor = "#FFAABBCC",
            BorderColor = "#FF00FF00",
            BorderWidth = 8,
            CornerRadius = 24,
        }, text.Square);
        Assert.Equal(SurroundKind.Glow, item.Surround.Kind);
        Assert.Equal(0.05, item.Surround.Size);
        Assert.Equal(0.8, item.Transform.Opacity);
        Assert.Equal(TransitionKind.SlideUp, item.Entry.Kind);
        Assert.Equal(Sec / 2, item.Entry.DurationTicks);
        Assert.Equal(TransitionEasing.CubicOut, item.Entry.Easing);
        Assert.Equal(TransitionKind.Fade, item.Exit.Kind);
        Assert.Equal(Sec / 4, item.Exit.DurationTicks);
        Assert.NotSame(style.Entry, item.Entry);

        // a plain text is another kind: it keeps the built-in look
        var plain = session.AddText(2 * Sec, Sec);
        Assert.Null(plain.Surround);
        Assert.Null(plain.Entry);
        Assert.Null(Assert.IsType<TextContent>(plain.Content).Font);
    }

    [Fact]
    public void A_shape_style_keeps_the_kind_the_shape_is_added_as()
    {
        var source = new EditorSession(NewProject(), null, null).AddShape(0, Sec, ShapeKind.Star);
        var content = (ShapeContent)source.Content;
        content.StrokeColor = "#FF0000FF";
        content.StrokeWidth = 9;
        content.Dash = ShapeDash.Dotted;
        content.Fill = true;
        content.StarPoints = 7;
        source.Entry = new Transition { Kind = TransitionKind.Draw, DurationTicks = Sec };
        source.Exit = null;
        var style = ItemStyle.Capture(source, NewProject().Output);

        var session = new EditorSession(NewProject(), null, null) { NewItemStyle = _ => style };
        var rectangle = (ShapeContent)session.AddShape(0, Sec).Content;
        Assert.Equal(ShapeKind.Rectangle, rectangle.Kind);
        Assert.Equal("#FF0000FF", rectangle.StrokeColor);
        Assert.Equal(9, rectangle.StrokeWidth);
        Assert.Equal(ShapeDash.Dotted, rectangle.Dash);
        Assert.True(rectangle.Fill);
        Assert.Equal(7, rectangle.StarPoints);
        Assert.Equal(TransitionKind.Draw, session.Project.Items[0].Entry.Kind);

        var arrow = (ShapeContent)session.AddShape(2 * Sec, Sec, ShapeKind.Arrow).Content;
        Assert.Equal(ShapeKind.Arrow, arrow.Kind);
        Assert.Equal(9, arrow.StrokeWidth);
        Assert.Equal(TransitionKind.Draw, session.Project.Items[1].Entry.Kind);
    }

    [Fact]
    public void A_style_the_project_would_refuse_leaves_the_built_in_look_and_still_adds()
    {
        var style = TextBoxStyle();
        style.Surround.Size = 7; // past Surround.MaxSize
        var failures = 0;
        var session = new EditorSession(NewProject(), null, null) { NewItemStyle = _ => style };
        session.ValidationFailed += (_, _) => failures++;

        var item = session.AddTextSquare(0, Sec, "Text");

        Assert.NotNull(item);
        Assert.Equal(0, failures);
        Assert.Null(item.Surround);
        Assert.Null(((TextContent)item.Content).Font);
    }

    [Fact]
    public void Unreadable_json_is_no_style()
    {
        Assert.Null(ItemStyle.FromJson(null));
        Assert.Null(ItemStyle.FromJson("{not json"));
        Assert.Null(ItemStyle.FromJson("{\"Kind\":\"NoSuchKind\"}"));
        Assert.Null(ItemStyle.FromJson("{\"Kind\":\"Text\"}"));
    }

    [Fact]
    public void The_inspector_saves_reports_and_resets_the_default_for_the_selected_kind()
    {
        var settings = new SettingsVideoEditor();
        var saves = 0;
        using var store = new NewItemStyleStore(settings, () => saves++);
        var session = new EditorSession(NewProject(), null, null) { NewItemStyle = store.Get };
        var inspector = new SelectedItemViewModel { Session = session, StyleStore = store };

        var box = session.AddTextSquare(0, Sec, "First");
        session.Select(box.Id);
        Assert.True(inspector.ShowStyleDefault);
        Assert.Equal("Use this style for new text boxes", inspector.StyleDefaultSaveLabel);
        Assert.False(inspector.CanResetStyleDefault);
        Assert.False(inspector.StyleIsDefault);

        inspector.TextColorHex = "#FF00AAFF";
        inspector.TextBoxPadding = 24;
        ((System.Windows.Input.ICommand)inspector.CommandSaveStyleDefault).Execute(null);
        Assert.Equal(1, saves);
        Assert.True(inspector.StyleIsDefault);
        Assert.False(inspector.CanSaveStyleDefault);
        Assert.True(inspector.CanResetStyleDefault);
        Assert.Equal("New text boxes start with this style.", inspector.StyleDefaultCurrentText);

        // an edit made in the panel itself takes the selection off the default
        inspector.TextBoxPadding = 30;
        Assert.False(inspector.StyleIsDefault);

        var next = session.AddTextSquare(2 * Sec, Sec, "Second");
        Assert.Equal("#FF00AAFF", ((TextContent)next.Content).Color);
        Assert.Equal(24, ((TextContent)next.Content).Square.Padding);

        ((System.Windows.Input.ICommand)inspector.CommandResetStyleDefault).Execute(null);
        Assert.False(inspector.CanResetStyleDefault);
        Assert.Empty(settings.NewItemStyles);
        var built = session.AddTextSquare(4 * Sec, Sec, "Third");
        Assert.Equal("#FFFFFFFF", ((TextContent)built.Content).Color);

        // a kind without a style (a video clip, an effect) has no row
        session.ClearSelection();
        Assert.False(inspector.ShowStyleDefault);
    }

    [Fact]
    public void Saved_styles_survive_the_settings_file()
    {
        var settings = new SettingsVideoEditor
        {
            NewItemStyles = new Dictionary<string, string> { ["TextBox"] = TextBoxStyle().ToJson() },
        };
        using var store = new NewItemStyleStore(settings, null);
        var style = store.Get(ItemStyleKind.TextBox);
        Assert.NotNull(style);
        Assert.Equal("Arial", ((TextContent)style.Content).Font);
        Assert.Null(store.Get(ItemStyleKind.Shape));
    }
}
