using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Utilities;

namespace FlickSnap.Drawing.Graphics
{
    [Flags]
    public enum InlineTextStyle
    {
        None = 0,
        Bold = 1,
        Italic = 2,
        Underline = 4,
    }

    public readonly record struct TextStyle(InlineTextStyle Mask, InlineTextStyle Value)
    {
        public InlineTextStyle Resolve(InlineTextStyle defaults) => (defaults & ~Mask) | (Value & Mask);

        public TextStyle With(InlineTextStyle flag, bool enabled) =>
            new(Mask | flag, enabled ? Value | flag : Value & ~flag);

        public Typeface Apply(Typeface typeface) => new(typeface.FontFamily,
            Mask.HasFlag(InlineTextStyle.Italic)
                ? (Value.HasFlag(InlineTextStyle.Italic) ? FontStyle.Italic : FontStyle.Normal)
                : typeface.Style,
            Mask.HasFlag(InlineTextStyle.Bold)
                ? (Value.HasFlag(InlineTextStyle.Bold) ? FontWeight.Bold : FontWeight.Normal)
                : typeface.Weight,
            typeface.Stretch);
    }

    public readonly record struct TextStyleRun(int Start, int Length, TextStyle Style);

    internal static class TextStyleRuns
    {
        public static TextStyle[] Expand(TextStyleRun[] runs, int length)
        {
            var styles = new TextStyle[length];
            if (runs != null)
                foreach (var run in runs)
                {
                    if (run.Start >= 0 && run.Start < length && run.Length > 0)
                        Array.Fill(styles, run.Style, run.Start, Math.Min(run.Length, length - run.Start));
                }
            return styles;
        }

        public static TextStyleRun[] Compact(ReadOnlySpan<TextStyle> styles)
        {
            List<TextStyleRun> runs = null;
            var start = 0;
            while (start < styles.Length)
            {
                var style = styles[start];
                var end = start + 1;
                while (end < styles.Length && styles[end] == style)
                    end++;
                if (style.Mask != InlineTextStyle.None)
                    (runs ??= new List<TextStyleRun>()).Add(new TextStyleRun(start, end - start, style));
                start = end;
            }
            return runs?.ToArray();
        }

        public static FormattedText Format(string text, Typeface typeface, double size, IBrush brush,
            TextStyleRun[] runs, int offset = 0)
        {
            var result = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                typeface, size, brush);
            if (runs == null)
                return result;

            foreach (var run in runs)
            {
                var start = Math.Max((long)run.Start - offset, 0);
                var end = Math.Min((long)run.Start - offset + run.Length, text.Length);
                if (start >= end)
                    continue;
                result.SetFontTypeface(run.Style.Apply(typeface), (int)start, (int)(end - start));
                if (run.Style.Value.HasFlag(InlineTextStyle.Underline))
                    result.SetTextDecorations(TextDecorations.Underline, (int)start, (int)(end - start));
            }
            return result;
        }

        public static IReadOnlyList<ValueSpan<TextRunProperties>> ForPresenter(string text, TextStyleRun[] runs,
            Typeface typeface, double size, IBrush brush, int preeditStart, int preeditLength)
        {
            var styles = Expand(runs, text.Length - preeditLength);
            var result = new List<ValueSpan<TextRunProperties>>();
            if (preeditLength > 0)
                result.Add(new ValueSpan<TextRunProperties>(preeditStart, preeditLength,
                    new GenericTextRunProperties(typeface, size, TextDecorations.Underline, brush)));

            for (var start = 0; start < styles.Length;)
            {
                var style = styles[start];
                var end = start + 1;
                while (end < styles.Length && styles[end] == style && (preeditLength == 0 || end != preeditStart))
                    end++;
                if (style.Mask != InlineTextStyle.None)
                {
                    var index = start >= preeditStart ? start + preeditLength : start;
                    var decoration = style.Value.HasFlag(InlineTextStyle.Underline) ? TextDecorations.Underline : null;
                    result.Add(new ValueSpan<TextRunProperties>(index, end - start,
                        new GenericTextRunProperties(style.Apply(typeface), size, decoration, brush)));
                }
                start = end;
            }
            result.Sort((left, right) => left.Start.CompareTo(right.Start));
            return result;
        }
    }
}
