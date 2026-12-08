using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Media;
using FlickSnap.Drawing.Graphics;

namespace FlickSnap.Drawing.Tools
{
    public sealed class InlineTextEdit(TextBox editor, Func<string> readText, Func<TextStyleRun[]> readStyles,
        Action<string, TextStyleRun[]> write, InlineTextStyle defaults = InlineTextStyle.None, TextStyle? typingStyle = null)
    {
        private readonly record struct Snapshot(string Text, TextStyleRun[] Runs, int Start, int End);

        private readonly Stack<Snapshot> _undo = new();
        private readonly Stack<Snapshot> _redo = new();
        private TextStyle? _typingStyle = typingStyle;

        public InlineTextPresenter Presenter { get; set; }
        public bool Restoring { get; private set; }
        public bool Backspacing { get; set; }

        internal InlineTextEdit(TextBox editor, GraphicText graphic, TextStyle? typingStyle)
            : this(editor, () => graphic.Body, () => graphic.InlineStyles, (text, runs) =>
            {
                graphic.InlineStyles = runs;
                graphic.Body = text;
            }, (graphic.FontWeight >= FontWeight.Bold ? InlineTextStyle.Bold : InlineTextStyle.None)
                | (graphic.FontStyle != FontStyle.Normal ? InlineTextStyle.Italic : InlineTextStyle.None), typingStyle)
        { }

        private (int Start, int End) Selection(int length) =>
            (Math.Clamp(Math.Min(editor.SelectionStart, editor.SelectionEnd), 0, length),
             Math.Clamp(Math.Max(editor.SelectionStart, editor.SelectionEnd), 0, length));

        private TextStyle AtCaret(TextStyle[] styles, int position) =>
            _typingStyle ?? (styles.Length == 0 ? default : styles[Math.Max(0, position - 1)]);

        public InlineTextStyle CurrentStyle
        {
            get
            {
                var runs = readStyles();
                var length = readText()?.Length ?? 0;
                if (runs == null)
                {
                    var (first, last) = Selection(length);
                    return _typingStyle is { } style && (first == last || (first == 0 && last == length))
                        ? style.Resolve(defaults) : defaults;
                }
                var styles = TextStyleRuns.Expand(runs, length);
                var (start, end) = Selection(styles.Length);
                if (start == end)
                    return AtCaret(styles, start).Resolve(defaults);
                var common = styles[start].Resolve(defaults);
                for (var i = start + 1; i < end; i++)
                    common &= styles[i].Resolve(defaults);
                return common;
            }
        }

        public void Toggle(InlineTextStyle flag)
        {
            var text = readText();
            var styles = TextStyleRuns.Expand(readStyles(), text?.Length ?? 0);
            var (start, end) = Selection(styles.Length);
            var enable = (CurrentStyle & flag) == 0;
            if (start == end)
            {
                _typingStyle = AtCaret(styles, start).With(flag, enable);
                return;
            }

            Remember();
            for (var i = start; i < end; i++)
                styles[i] = styles[i].With(flag, enable);
            write(text, TextStyleRuns.Compact(styles));
            _typingStyle = null;
        }

        public void ClearTypingStyle() => _typingStyle = null;

        public (string Text, TextStyleRun[] Runs) GetSelectedFragment()
        {
            var text = readText() ?? "";
            var (start, end) = Selection(text.Length);
            if (start == end)
                return default;
            var styles = TextStyleRuns.Expand(readStyles(), text.Length);
            return (text[start..end], TextStyleRuns.Compact(styles.AsSpan(start, end - start)));
        }

        public void UpdateText(string text)
        {
            var old = readText() ?? string.Empty;
            var backspacing = Backspacing;
            Backspacing = false;
            if (old == text)
                return;

            Remember();
            var oldRuns = readStyles();
            if (oldRuns == null && _typingStyle == null)
            {
                write(text, null);
                return;
            }

            var styles = TextStyleRuns.Expand(oldRuns, old.Length);
            var next = new TextStyle[text.Length];
            var (start, end) = Selection(old.Length);
            if (start == end && text.Length < old.Length)
            {
                var removed = old.Length - text.Length;
                if (backspacing)
                    start = Math.Max(0, start - removed);
                else
                    end = Math.Min(old.Length, end + removed);
            }
            var tail = old.Length - end;
            // TextChanging arrives before the typing gesture moves its selection. Favor that
            // range so identical characters on either side keep their own styles.
            if (start + tail > text.Length || !old.AsSpan(0, start).SequenceEqual(text.AsSpan(0, start))
                || !old.AsSpan(end).SequenceEqual(text.AsSpan(text.Length - tail)))
            {
                start = 0;
                while (start < old.Length && start < text.Length && old[start] == text[start])
                    start++;
                tail = 0;
                while (tail < old.Length - start && tail < text.Length - start && old[^(tail + 1)] == text[^(tail + 1)])
                    tail++;
                end = old.Length - tail;
            }

            styles.AsSpan(0, start).CopyTo(next);
            var insertedStyle = _typingStyle ?? (end > start && start < styles.Length ? styles[start] : AtCaret(styles, start));
            next.AsSpan(start, text.Length - start - tail).Fill(insertedStyle);
            styles.AsSpan(old.Length - tail).CopyTo(next.AsSpan(text.Length - tail));
            write(text, TextStyleRuns.Compact(next));
        }

        public void Trim(string text)
        {
            var trimmed = text.Trim();
            if (text == trimmed)
                return;
            var runs = readStyles();
            if (runs != null)
            {
                var styles = TextStyleRuns.Expand(runs, text.Length);
                runs = TextStyleRuns.Compact(styles.AsSpan(text.Length - text.TrimStart().Length, trimmed.Length));
            }
            write(trimmed, runs);
        }

        public void Paste(string text, TextStyleRun[] pastedRuns)
        {
            var old = readText() ?? string.Empty;
            var (start, end) = Selection(old.Length);
            var nextText = string.Concat(old.AsSpan(0, start), text, old.AsSpan(end));
            var oldStyles = TextStyleRuns.Expand(readStyles(), old.Length);
            var nextStyles = new TextStyle[nextText.Length];
            oldStyles.AsSpan(0, start).CopyTo(nextStyles);
            TextStyleRuns.Expand(pastedRuns, text.Length).CopyTo(nextStyles, start);
            oldStyles.AsSpan(end).CopyTo(nextStyles.AsSpan(start + text.Length));

            Remember();
            var caret = start + text.Length;
            Apply(new Snapshot(nextText, TextStyleRuns.Compact(nextStyles), caret, caret));
        }

        private Snapshot Capture() => new(readText(), readStyles(),
            editor.SelectionStart, editor.SelectionEnd);

        private void Remember()
        {
            _undo.Push(Capture());
            _redo.Clear();
        }

        public void Undo(bool redo)
        {
            var source = redo ? _redo : _undo;
            if (!source.TryPop(out var snapshot))
                return;
            (redo ? _undo : _redo).Push(Capture());
            Apply(snapshot);
        }

        private void Apply(Snapshot snapshot)
        {
            Restoring = true;
            try
            {
                write(snapshot.Text, snapshot.Runs);
                editor.Text = snapshot.Text;
                editor.CaretIndex = snapshot.End;
                editor.SelectionStart = snapshot.Start;
                editor.SelectionEnd = snapshot.End;
                _typingStyle = null;
            }
            finally
            {
                Restoring = false;
            }
        }
    }
}
