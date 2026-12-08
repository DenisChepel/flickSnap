using System;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using FlickSnap.Drawing.Graphics;

namespace FlickSnap.Drawing.Tools
{
    public sealed class InlineTextPresenter : TextPresenter
    {
        private readonly GraphicText _graphic;
        private TextStyleRun[] _styles;

        public InlineTextPresenter() { }

        internal InlineTextPresenter(GraphicText graphic) => _graphic = graphic;

        public void SetStyles(TextStyleRun[] styles)
        {
            _styles = styles;
            RefreshStyles();
        }

        public void RefreshStyles() => InvalidateTextLayout();

        protected override TextLayout CreateTextLayout()
        {
            var layout = base.CreateTextLayout();
            var styles = _graphic?.InlineStyles ?? _styles;
            if (styles == null)
                return layout;

            using (layout)
            {
                var preedit = PreeditText ?? string.Empty;
                var text = Text ?? string.Empty;
                var caret = Math.Clamp(CaretIndex, 0, text.Length);
                text = text.Insert(caret, preedit);
                var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
                return new TextLayout(text, typeface, FontSize, Foreground, TextAlignment, TextWrapping,
                    flowDirection: FlowDirection, maxWidth: layout.MaxWidth, maxHeight: layout.MaxHeight,
                    lineHeight: LineHeight, letterSpacing: LetterSpacing, fontFeatures: FontFeatures,
                    textStyleOverrides: TextStyleRuns.ForPresenter(text, styles,
                        typeface, FontSize, Foreground, caret, preedit.Length));
            }
        }
    }
}
