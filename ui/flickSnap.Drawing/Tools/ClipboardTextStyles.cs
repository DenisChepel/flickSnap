using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using FlickSnap.Drawing.Graphics;

namespace FlickSnap.Drawing.Tools
{
    /// <summary>Reads the supported inline styles from clipboard HTML. The clipboard's text
    /// representation supplies the characters and line breaks that actually get pasted.</summary>
    internal static partial class ClipboardTextStyles
    {
        private const int MaxHtmlBytes = 1024 * 1024;
        private const InlineTextStyle AllStyles = InlineTextStyle.Bold | InlineTextStyle.Italic | InlineTextStyle.Underline;

        [GeneratedRegex("""<!--[\s\S]*?-->|<![^>]*>|</?(?<tag>[a-zA-Z][\w:-]*)(?<attrs>(?:"[^"]*"|'[^']*'|[^"'>])*?)>|[^<]+|<""",
            RegexOptions.CultureInvariant, 250)]
        private static partial Regex Tokens();

        [GeneratedRegex("""(?<name>[^\s=/'"<>]+)(?:\s*=\s*(?:"(?<value>[^"]*)"|'(?<value>[^']*)'|(?<value>[^\s>]+)))?""",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
        private static partial Regex Attributes();

        [GeneratedRegex(@"^(?<key>StartFragment|EndFragment):[ 	]*(?<offset>[0-9]+)",
            RegexOptions.Multiline | RegexOptions.CultureInvariant)]
        private static partial Regex FragmentOffsets();

        private readonly record struct Scope(string Tag, InlineTextStyle Style, bool Hidden);

        public static TextStyleRun[] Read(byte[] data, string text)
        {
            if (data is not { Length: > 0 and <= MaxHtmlBytes } || string.IsNullOrEmpty(text) || text.Length > MaxHtmlBytes)
                return null;

            var html = Encoding.UTF8.GetString(data).TrimEnd('\0');
            var (start, end) = GetFragment(data, html);
            if (start >= end)
                return null;

            try
            {
                var styles = new TextStyle[text.Length];
                var scopes = new List<Scope> { new("", InlineTextStyle.None, false) };
                var plainIndex = 0;
                var previous = InlineTextStyle.None;
                foreach (Match token in Tokens().Matches(html))
                {
                    if (token.Index >= end)
                        break;

                    if (token.Groups["tag"].Success)
                    {
                        if (!ApplyTag(token, scopes))
                            return null;
                        continue;
                    }

                    var scope = scopes[^1];
                    if (scope.Hidden || token.Value.StartsWith("<!", StringComparison.Ordinal))
                        continue;
                    var from = Math.Max(start, token.Index);
                    var to = Math.Min(end, token.Index + token.Length);
                    if (from >= to)
                        continue;
                    var decoded = WebUtility.HtmlDecode(html[from..to]);
                    foreach (var character in decoded)
                    {
                        if (char.IsWhiteSpace(character) || character == '\u007f')
                            continue;

                        // Plain text already has the source application's whitespace, including
                        // block breaks. Only adopt styles if the visible characters agree.
                        var whitespaceStart = plainIndex;
                        while (plainIndex < text.Length && char.IsWhiteSpace(text[plainIndex]))
                            plainIndex++;
                        if (plainIndex == text.Length || text[plainIndex] != character)
                            return null;
                        var whitespaceStyle = new TextStyle(AllStyles, previous & scope.Style);
                        styles.AsSpan(whitespaceStart, plainIndex - whitespaceStart).Fill(whitespaceStyle);
                        styles[plainIndex++] = new TextStyle(AllStyles, scope.Style);
                        previous = scope.Style;
                    }
                }

                var trailing = plainIndex;
                while (plainIndex < text.Length && char.IsWhiteSpace(text[plainIndex]))
                    plainIndex++;
                if (plainIndex != text.Length || trailing == 0)
                    return null;
                styles.AsSpan(trailing).Fill(new TextStyle(AllStyles, InlineTextStyle.None));
                return TextStyleRuns.Compact(styles);
            }
            catch (RegexMatchTimeoutException)
            {
                return null;
            }
        }

        private static (int Start, int End) GetFragment(byte[] data, string html)
        {
            // CF_HTML offsets refer to UTF-8 bytes, including the header. Keep the surrounding
            // markup before the fragment so inherited formatting applies to a partial selection.
            if (html.StartsWith("Version:", StringComparison.Ordinal))
            {
                var start = -1;
                var end = -1;
                foreach (Match field in FragmentOffsets().Matches(html[..Math.Min(html.Length, 4096)]))
                {
                    if (!int.TryParse(field.Groups["offset"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var offset))
                        continue;
                    if (field.Groups["key"].Value == "StartFragment")
                        start = offset;
                    else
                        end = offset;
                }
                if (start >= 0 && end > start && end <= data.Length)
                    return (Encoding.UTF8.GetCharCount(data.AsSpan(0, start)),
                        Math.Min(html.Length, Encoding.UTF8.GetCharCount(data.AsSpan(0, end))));
            }

            const string begin = "<!--StartFragment";
            var marker = html.IndexOf(begin, StringComparison.OrdinalIgnoreCase);
            if (marker >= 0)
            {
                var start = html.IndexOf("-->", marker + begin.Length, StringComparison.Ordinal);
                var end = html.IndexOf("<!--EndFragment", marker + begin.Length, StringComparison.OrdinalIgnoreCase);
                if (start >= 0 && end >= start + 3)
                    return (start + 3, end);
            }
            return html.StartsWith("Version:", StringComparison.Ordinal) ? (0, 0) : (0, html.Length);
        }

        private static bool ApplyTag(Match token, List<Scope> scopes)
        {
            var tag = token.Groups["tag"].Value.ToLowerInvariant();
            if (token.Value[1] == '/')
            {
                for (var i = scopes.Count - 1; i > 0; i--)
                {
                    if (scopes[i].Tag != tag)
                        continue;
                    scopes.RemoveRange(i, scopes.Count - i);
                    break;
                }
                return true;
            }
            if (tag is "area" or "base" or "br" or "col" or "embed" or "hr" or "img" or "input" or "link"
                or "meta" or "param" or "source" or "track" or "wbr" || token.Value.EndsWith("/>", StringComparison.Ordinal))
                return true;
            if (scopes.Count >= 256)
                return false;

            var parent = scopes[^1];
            var style = parent.Style | (tag switch
            {
                "b" or "strong" => InlineTextStyle.Bold,
                "i" or "em" => InlineTextStyle.Italic,
                "u" => InlineTextStyle.Underline,
                _ => InlineTextStyle.None
            });
            foreach (Match attribute in Attributes().Matches(token.Groups["attrs"].Value))
            {
                if (!attribute.Groups["name"].Value.Equals("style", StringComparison.OrdinalIgnoreCase))
                    continue;
                style = ApplyCss(style, WebUtility.HtmlDecode(attribute.Groups["value"].Value));
                break;
            }
            scopes.Add(new Scope(tag, style, parent.Hidden || tag is "head" or "script" or "style" or "template"));
            return true;
        }

        private static InlineTextStyle ApplyCss(InlineTextStyle style, string css)
        {
            foreach (var declaration in css.Split(';'))
            {
                var colon = declaration.IndexOf(':');
                if (colon < 0)
                    continue;
                var name = declaration[..colon].Trim().ToLowerInvariant();
                var value = declaration[(colon + 1)..].Split('!', 2)[0].Trim().ToLowerInvariant();
                switch (name)
                {
                    case "font-weight":
                        if (value is "bold" or "bolder" || int.TryParse(value, out var weight) && weight >= 600)
                            style |= InlineTextStyle.Bold;
                        else if (value is "normal" or "lighter" || int.TryParse(value, out _))
                            style &= ~InlineTextStyle.Bold;
                        break;
                    case "font-style":
                        if (value == "italic" || value.StartsWith("oblique", StringComparison.Ordinal))
                            style |= InlineTextStyle.Italic;
                        else if (value == "normal")
                            style &= ~InlineTextStyle.Italic;
                        break;
                    case "text-decoration":
                    case "text-decoration-line":
                        if (Array.Exists(value.Split((char[])null, StringSplitOptions.RemoveEmptyEntries), part => part == "underline"))
                            style |= InlineTextStyle.Underline;
                        break;
                }
            }
            return style;
        }
    }
}
