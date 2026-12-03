using System;
using System.IO;
using System.Threading;
using SkiaSharp;

namespace FlickSnap.VideoSDK.Composition
{
    /// <summary>
    /// Typefaces for text items. The default face is Inter, the font the image editor and the app's
    /// own controls default to. Skia cannot find Inter by family name: the app registers it with
    /// Avalonia only, and it is not installed with the OS, so <c>SKTypeface.FromFamilyName("Inter")</c>
    /// silently returns the system default (Segoe UI on Windows). Its metrics are not symmetric around
    /// the capitals, so box text sat visibly low. The face is therefore loaded from this assembly's
    /// embedded copy, which also reaches the export process.
    /// </summary>
    internal static class TextTypefaces
    {
        /// <summary>The family name an item may store for the embedded default face.</summary>
        public const string DefaultFamily = "Inter";

        private const string InterResource = "FlickSnap.VideoSDK.Fonts.Inter-Regular.ttf";

        // Skia reads glyph data from the typeface's data for the typeface's whole life, so the one
        // shared instance is held until the process exits and never disposed.
        private static readonly Lazy<SKTypeface> _inter =
            new Lazy<SKTypeface>(LoadInter, LazyThreadSafetyMode.ExecutionAndPublication);

        /// <summary>
        /// The typeface for <paramref name="family"/>: the embedded Inter for null, blank or "Inter",
        /// otherwise the installed family (or Skia's default when it is missing). The caller disposes
        /// the result only when <paramref name="owned"/> is true; the shared Inter must stay alive.
        /// </summary>
        public static SKTypeface Resolve(string family, out bool owned)
        {
            var name = family?.Trim();
            if (String.IsNullOrEmpty(name) || String.Equals(name, DefaultFamily, StringComparison.OrdinalIgnoreCase))
            {
                if (_inter.Value is { } inter)
                {
                    owned = false;
                    return inter;
                }

                owned = true;
                return SKTypeface.FromFamilyName(DefaultFamily) ?? SKTypeface.CreateDefault();
            }

            owned = true;
            return SKTypeface.FromFamilyName(name) ?? SKTypeface.CreateDefault();
        }

        private static SKTypeface LoadInter()
        {
            try
            {
                using var stream = typeof(TextTypefaces).Assembly.GetManifestResourceStream(InterResource);
                if (stream == null)
                    return null;

                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                // SKData copies the bytes; the typeface keeps its own reference to them.
                using var data = SKData.CreateCopy(copy.ToArray());
                return SKTypeface.FromData(data);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                return null;
            }
        }
    }
}
