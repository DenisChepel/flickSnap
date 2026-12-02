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
                var key = (text, FontName, FontSize, FontStyle, FontWeight, FontStretch);
                if (!key.Equals(_naturalWidthKey))
                {
                    var form = new FormattedText(text, CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight, BodyTypeface, FontSize, null);
                    _naturalWidth = Math.Ceiling(form.Width);
                    _naturalWidthKey = key;
                }
                return _naturalWidth;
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
                context.DrawText(CreateFormattedText(), new Point(Left + Padding, Top + Padding));
        }

        internal override void DrawShadowSilhouette(DrawingContext context)
        {
            using (context.PushTransform(MatrixHelper.Rotation(Angle, CenterOfRotation)))
                DrawObjectImpl(context, false);
        }
    }
}
