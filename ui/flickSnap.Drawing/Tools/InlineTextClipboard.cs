using System;
using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Input;
using Avalonia.Input.Platform;
using FlickSnap.Drawing.Graphics;

namespace FlickSnap.Drawing.Tools
{
    public static class InlineTextClipboard
    {
        private static readonly DataFormat<byte[]>[] HtmlFormats =
        {
            DataFormat.CreateBytesPlatformFormat("HTML Format"),
            DataFormat.CreateBytesPlatformFormat("public.html"),
            DataFormat.CreateBytesPlatformFormat("text/html"),
        };

        public static async Task<bool> WriteAsync(IClipboard clipboard, string text, TextStyleRun[] runs)
        {
            try
            {
                if (runs == null)
                {
                    await clipboard.SetTextAsync(text).ConfigureAwait(true);
                    return true;
                }

                var fragment = new StringBuilder("<span style=\"white-space: pre-wrap\">");
                var start = 0;
                foreach (var run in runs)
                {
                    Append(text[start..run.Start]);
                    var style = run.Style.Resolve(InlineTextStyle.None);
                    if (style.HasFlag(InlineTextStyle.Bold)) fragment.Append("<b>");
                    if (style.HasFlag(InlineTextStyle.Italic)) fragment.Append("<i>");
                    if (style.HasFlag(InlineTextStyle.Underline)) fragment.Append("<u>");
                    start = run.Start + run.Length;
                    Append(text[run.Start..start]);
                    if (style.HasFlag(InlineTextStyle.Underline)) fragment.Append("</u>");
                    if (style.HasFlag(InlineTextStyle.Italic)) fragment.Append("</i>");
                    if (style.HasFlag(InlineTextStyle.Bold)) fragment.Append("</b>");
                }
                Append(text[start..]);
                fragment.Append("</span>");

                var transfer = new DataTransfer();
                transfer.Add(DataTransferItem.CreateText(text));
                var format = OperatingSystem.IsWindows() ? HtmlFormats[0] : OperatingSystem.IsMacOS() ? HtmlFormats[1] : HtmlFormats[2];
                var html = OperatingSystem.IsWindows() ? WindowsHtml(fragment.ToString()) : fragment.ToString();
                transfer.Add(DataTransferItem.Create(format, Encoding.UTF8.GetBytes(html)));
                await clipboard.SetDataAsync(transfer).ConfigureAwait(true);
                return true;

                void Append(string value) =>
                    fragment.Append(WebUtility.HtmlEncode(value).ReplaceLineEndings("<br>"));
            }
            catch (Exception ex) when (IsClipboardFailure(ex))
            {
                Trace.TraceWarning("Could not write clipboard text: {0}", ex.Message);
                return false;
            }
        }

        private static string WindowsHtml(string fragment)
        {
            const string header = "Version:1.0\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n";
            const string prefix = "<html><body><!--StartFragment-->";
            const string suffix = "<!--EndFragment--></body></html>";
            var startHtml = string.Format(CultureInfo.InvariantCulture, header, 0, 0, 0, 0).Length;
            var startFragment = startHtml + prefix.Length;
            var endFragment = startFragment + Encoding.UTF8.GetByteCount(fragment);
            return string.Format(CultureInfo.InvariantCulture, header, startHtml, endFragment + suffix.Length,
                startFragment, endFragment) + prefix + fragment + suffix;
        }

        public static async Task<(string Text, TextStyleRun[] Runs)> ReadAsync(IClipboard clipboard)
        {
            try
            {
                using var data = await clipboard.TryGetDataAsync().ConfigureAwait(true);
                if (data == null)
                    return default;

                var text = await data.TryGetTextAsync().ConfigureAwait(true);
                if (string.IsNullOrEmpty(text))
                    return default;

                try
                {
                    foreach (var format in HtmlFormats)
                    {
                        if (!data.Contains(format))
                            continue;
                        var html = await data.TryGetValueAsync(format).ConfigureAwait(true);
                        var normalized = text.Replace("\u007f", "", StringComparison.Ordinal);
                        var runs = ClipboardTextStyles.Read(html, normalized);
                        if (runs != null)
                            return (normalized, runs);
                    }
                }
                catch (Exception ex) when (IsClipboardFailure(ex))
                {
                    Trace.TraceWarning("Could not read HTML clipboard data: {0}", ex.Message);
                }

                return (text, null);
            }
            catch (Exception ex) when (IsClipboardFailure(ex))
            {
                Trace.TraceWarning("Could not read clipboard text: {0}", ex.Message);
                return default;
            }
        }

        private static bool IsClipboardFailure(Exception ex) =>
            ex is COMException or IOException or InvalidOperationException or UnauthorizedAccessException
                or TimeoutException or NotSupportedException;
    }
}
