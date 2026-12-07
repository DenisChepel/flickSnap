using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Media;
using FlickSnap.Config;
using FlickSnap.Drawing.Rendering;
using FlickSnap.Localization;

namespace FlickSnap.Drawing.Graphics
{
    [GraphicDesc("Text Box", Skills = Skill.Color | Skill.Fill | Skill.Stroke | Skill.Font
        | Skill.Angle | Skill.Radius | Skill.BorderColor | Skill.TextBoxPadding)]
    public sealed class GraphicTextSquare : GraphicText
    {
        private Color _borderColor = Colors.White;
        private double _textBoxPadding = SavedToolSettings.DefaultTextBoxPadding;
        [Transient] private object _naturalWidthKey;
        [Transient] private double _naturalWidth;
        [Transient] private object _capOffsetKey;
        [Transient] private double _capOffset;
        [Transient] private object _textOffsetKey;
        [Transient] private Vector _textOffset;

        public GraphicTextSquare() { }

        public GraphicTextSquare(DrawingCanvas canvas, Point origin) : base(canvas, origin)
        {
            Body = Loc.T("Editor_TextSquarePlaceholder");
            CornerRadius = canvas.CornerRadius;
            BorderColor = canvas.BorderColor;
            TextBoxPadding = canvas.TextBoxPadding;
        }

        public Color BorderColor
        {
            get => _borderColor;
            set => Set(ref _borderColor, value);
        }

        public double TextBoxPadding
        {
            get => _textBoxPadding;
            set
            {
                if (double.IsFinite(value))
                    SetAndNormalize(ref _textBoxPadding, Math.Max(0, value));
            }
        }

        public override double LineWidth
        {
            get => base.LineWidth;
            set
            {
                base.LineWidth = value;
                if (Body != null)
                    Normalize();
            }
        }

        private double BorderWidth => double.IsFinite(LineWidth) ? Math.Max(0, LineWidth) : 0;
        internal override double Padding => TextBoxPadding + BorderWidth;
        internal override bool ShadowIncludesText => false;
        internal override bool HasShadowSurface => HasFill || (BorderWidth > 0 && BorderColor.A > 0);

        internal override double TextLayoutWidth => BoxWidth > 0
            ? base.TextLayoutWidth
            : Math.Max(WidestWord, Math.Min(NaturalWidth, DefaultBoxWidth - 2 * Padding));

        private double NaturalWidth
        {
            get
            {
                var text = LayoutText;
                var key = (text, FontName, FontSize, FontStyle, FontWeight, FontStretch, Editing);
                if (!key.Equals(_naturalWidthKey))
                {
                    var form = new FormattedText(text, CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight, BodyTypeface, FontSize, null);
                    // The caret after a space needs the space's advance in the live editor.
                    _naturalWidth = Math.Ceiling(Editing ? form.WidthIncludingTrailingWhitespace : form.Width);
                    _naturalWidthKey = key;
                }
                return _naturalWidth;
            }
        }

        /// <summary>
        /// Moves the text inside the box without changing its size: down or up so the capitals
        /// sit centered between the top and bottom edges whatever the font's metrics, and, while
        /// the box is sized to its text, sideways so the glyphs' ink leaves the same gap to the
        /// left and the right edge (advance widths include side bearings that differ between the
        /// first and the last letter). The video editor's text box does the same.
        /// </summary>
        internal override Vector TextOffset
        {
            get
            {
                var form = CreateFormattedText();
                var layoutWidth = TextLayoutWidth;
                var key = (form, layoutWidth, BoxWidth);
                if (key.Equals(_textOffsetKey))
                    return _textOffset;

                double x = 0;
                if (BoxWidth <= 0 && NaturalWidth <= layoutWidth
                    && form.BuildGeometry(new Point()) is { } geometry)
                {
                    var ink = geometry.Bounds;
                    if (ink.Width > 0)
                        x = ((layoutWidth - ink.Right) - ink.Left) / 2;
                }

                _textOffset = new Vector(x, CapCenteringOffset);
                _textOffsetKey = key;
                return _textOffset;
            }
        }

        /// <summary>How far to move the text down (negative: up) so the room above the capitals
        /// equals the room below the last baseline. Every line has the same height, so that room
        /// is the same for any line count.</summary>
        private double CapCenteringOffset
        {
            get
            {
                var key = (FontName, FontSize, FontStyle, FontWeight, FontStretch);
                if (key.Equals(_capOffsetKey))
                    return _capOffset;

                var line = new FormattedText("H", CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, BodyTypeface, FontSize, Brushes.Black); // no geometry without a brush
                double offset = 0;
                if (line.BuildGeometry(new Point()) is { } geometry && geometry.Bounds.Height > 0)
                {
                    var above = geometry.Bounds.Top;
                    var below = line.Height - line.Baseline;
                    offset = (below - above) / 2;
                }

                _capOffset = offset;
                _capOffsetKey = key;
                return offset;
            }
        }

        internal override void DeclarePropertyEffects(Dictionary<string, InvalidationAspects> map)
        {
            base.DeclarePropertyEffects(map);
            map[nameof(TextBoxPadding)] = InvalidationAspects.Bounds | InvalidationAspects.Geometry | InvalidationAspects.Text;
        }

        protected override Size MeasureBox() =>
            new Size(TextLayoutWidth + 2 * Padding, CreateFormattedText().Height + 2 * Padding);

        protected override void DrawObjectImpl(DrawingContext context, bool showText)
        {
            var rect = UnrotatedBounds;
            var radius = ClampCornerRadius(rect);
            context.DrawRectangle(RenderResources.GetBrush(ObjectColor), null, rect, radius, radius);
            var width = BorderWidth;
            if (width > 0 && BorderColor.A > 0)
            {
                var strokeRect = rect.Deflate(width / 2);
                var strokeRadius = Math.Max(0, radius - width / 2);
                var pen = RenderResources.GetPen(BorderColor, width);
                // A thick stroke whose centerline has square corners still follows the outer curve.
                if (strokeRadius == 0 && radius > 0)
                {
                    using (context.PushClip(new RoundedRect(rect, radius)))
                        context.DrawRectangle(null, pen, strokeRect);
                }
                else
                {
                    context.DrawRectangle(null, pen, strokeRect, strokeRadius, strokeRadius);
                }
            }

            if (showText)
                context.DrawText(CreateFormattedText(), new Point(Left + Padding, Top + Padding) + TextOffset);
        }

        internal override void DrawShadowSilhouette(DrawingContext context)
        {
            using (context.PushTransform(MatrixHelper.Rotation(Angle, CenterOfRotation)))
                DrawObjectImpl(context, false);
        }
    }
}
