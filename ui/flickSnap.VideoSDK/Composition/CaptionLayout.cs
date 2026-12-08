using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using FlickSnap.VideoSDK.Model;
using SkiaSharp;

namespace FlickSnap.VideoSDK.Composition
{
    /// <summary>Measures and draws the same styled ranges for the gizmo, preview and export.</summary>
    internal sealed class CaptionLayout : IDisposable
    {
        private readonly record struct Line(int Start, int Length, float Width);
        private readonly record struct Run(int Start, int Length, CaptionStyle Style);

        private static readonly Regex Words = new(@"(?:[^\s\u200B]|[\u00A0\u2007\u202F])+",
            RegexOptions.CultureInvariant);
        private static readonly Regex Newlines = new(@"\r\n|[\r\n\u0085\u2028\u2029]", RegexOptions.CultureInvariant);

        private readonly string _text;
        private readonly CaptionStyleRun[] _styles;
        private readonly SKFont _font;
        private readonly SKFont[] _variants = new SKFont[4];
        private readonly List<Line> _lines = new();
        private readonly float _inset;

        public CaptionLayout(TextContent caption, SKFont font)
        {
            _font = font;
            _text = caption.Text ?? "";
            _styles = caption.InlineStyles;
            var paragraphs = new List<Line>();
            var start = 0;
            foreach (var newline in Newlines.EnumerateMatches(_text))
            {
                AddParagraph(newline.Index);
                start = newline.Index + newline.Length;
            }
            AddParagraph(_text.Length);

            if (caption.Square is not { } box)
            {
                _lines = paragraphs;
                Height = _lines.Count * font.Spacing;
                return;
            }

            _inset = (float)(box.Padding + box.BorderWidth);
            var natural = Width;
            var outerWidth = box.Width > 0 ? box.Width : Math.Min(TextSquareStyle.AutomaticMaxWidth, natural + 2 * _inset);
            var contentWidth = Math.Max(1, (float)outerWidth - 2 * _inset);
            if (natural > contentWidth)
            {
                foreach (var line in paragraphs)
                    foreach (var word in Words.EnumerateMatches(_text.AsSpan(line.Start, line.Length)))
                        contentWidth = Math.Max(contentWidth, Measure(line.Start + word.Index, word.Length));

                foreach (var line in paragraphs)
                    Wrap(line, contentWidth);
            }
            else
                _lines = paragraphs;

            Width = contentWidth + 2 * _inset;
            Height = _lines.Count * font.Spacing + 2 * _inset;

            void AddParagraph(int end)
            {
                // Line breaks and trailing spaces stay in the model. Only visible advances size the box.
                if (caption.Square != null)
                    while (end > start && _text[end - 1] is ' ' or '\t')
                        end--;
                var width = Measure(start, end - start);
                paragraphs.Add(new Line(start, end - start, width));
                Width = Math.Max(Width, width);
            }
        }

        public float Width { get; private set; }
        public float Height { get; }

        private void Wrap(Line line, float width)
        {
            if (line.Width <= width)
            {
                _lines.Add(line);
                return;
            }

            var start = line.Start;
            var end = start;
            var advance = 0f;
            foreach (var word in Words.EnumerateMatches(_text.AsSpan(line.Start, line.Length)))
            {
                var wordStart = line.Start + word.Index;
                var wordWidth = Measure(wordStart, word.Length);
                var gap = Measure(end, wordStart - end);
                if (advance + gap + wordWidth > width)
                {
                    if (end > start)
                        _lines.Add(new Line(start, end - start, advance));
                    start = wordStart;
                    advance = wordWidth;
                }
                else
                    advance += gap + wordWidth;
                end = wordStart + word.Length;
            }
            _lines.Add(new Line(start, end - start, advance));
        }

        private IEnumerable<Run> Runs(int start, int length)
        {
            var limit = start + length;
            var position = start;
            if (_styles != null)
                foreach (var range in _styles)
                {
                    if (range.Start < 0 || range.Length <= 0)
                        continue;
                    var from = Math.Max(position, range.Start);
                    var to = (int)Math.Min(limit, (long)range.Start + range.Length);
                    if (from >= to)
                        continue;
                    if (position < from)
                        yield return new Run(position, from - position, CaptionStyle.None);
                    yield return new Run(from, to - from, range.Style);
                    position = to;
                }
            if (position < limit)
                yield return new Run(position, limit - position, CaptionStyle.None);
        }

        private SKFont Font(CaptionStyle style)
        {
            var variant = (int)(style & (CaptionStyle.Bold | CaptionStyle.Italic));
            if (variant == 0)
                return _font;
            return _variants[variant] ??= new SKFont(_font.Typeface, _font.Size)
            {
                Subpixel = _font.Subpixel,
                Embolden = style.HasFlag(CaptionStyle.Bold),
                SkewX = style.HasFlag(CaptionStyle.Italic) ? -0.22f : 0,
            };
        }

        private float Measure(int start, int length)
        {
            if (_styles == null || _styles.Length == 0)
                return _font.MeasureText(_text.AsSpan(start, length));
            var width = 0f;
            foreach (var run in Runs(start, length))
                width += Font(run.Style).MeasureText(_text.AsSpan(run.Start, run.Length));
            return width;
        }

        public void Draw(SKCanvas canvas, SKPaint paint, TextAlign alignment, float verticalOffset)
        {
            var baseline = _inset - _font.Metrics.Ascent + verticalOffset;
            foreach (var line in _lines)
            {
                var x = alignment switch
                {
                    TextAlign.Center => (Width - line.Width) / 2,
                    TextAlign.Right => Width - _inset - line.Width,
                    _ => _inset,
                };
                foreach (var run in Runs(line.Start, line.Length))
                {
                    var font = Font(run.Style);
                    var text = _text.Substring(run.Start, run.Length);
                    var width = font.MeasureText(text);
                    canvas.DrawText(text, x, baseline, SKTextAlign.Left, font, paint);
                    if (run.Style.HasFlag(CaptionStyle.Underline))
                    {
                        var metrics = font.Metrics;
                        var y = baseline + (metrics.UnderlinePosition ?? font.Size / 10);
                        var thickness = Math.Max(1, metrics.UnderlineThickness ?? font.Size / 16);
                        canvas.DrawRect(x, y, width, thickness, paint);
                    }
                    x += width;
                }
                baseline += _font.Spacing;
            }
        }

        public void Dispose()
        {
            foreach (var font in _variants)
                font?.Dispose();
        }
    }
}
