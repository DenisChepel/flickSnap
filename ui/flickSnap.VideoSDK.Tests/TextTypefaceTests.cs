using System;
using FlickSnap.VideoSDK.Composition;
using SkiaSharp;
using Xunit;

namespace FlickSnap.VideoSDK.Tests
{
    /// <summary>
    /// Text items default to the embedded Inter. Skia cannot find Inter by family name, so a name
    /// lookup would silently land on the system default, whose metrics leave box text sitting low.
    /// </summary>
    public class TextTypefaceTests
    {
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("  ")]
        [InlineData("Inter")]
        [InlineData(" inter ")]
        public void The_default_and_the_name_Inter_resolve_to_the_embedded_face(string family)
        {
            var typeface = TextTypefaces.Resolve(family, out var owned);

            Assert.False(owned);
            Assert.Equal("Inter", typeface.FamilyName);
            Assert.Same(TextTypefaces.Resolve(null, out _), typeface);
        }

        [Fact]
        public void Another_family_is_a_typeface_the_caller_owns()
        {
            var typeface = TextTypefaces.Resolve("Arial", out var owned);
            try
            {
                Assert.True(owned);
                Assert.NotNull(typeface);
            }
            finally
            {
                typeface.Dispose();
            }
        }

        /// <summary>
        /// A text box lays its lines at <see cref="SKFont.Spacing"/> with the first baseline at the
        /// inset plus the ascent. For the capitals to sit centered between the box edges, the room
        /// above the cap height must equal the room below the baseline.
        /// </summary>
        [Fact]
        public void Capitals_sit_centered_in_a_line_of_the_default_face()
        {
            var typeface = TextTypefaces.Resolve(null, out _);
            using var font = new SKFont(typeface, 100);
            var metrics = font.Metrics;

            Assert.True(metrics.CapHeight > 0);
            var above = -metrics.Ascent - metrics.CapHeight;
            var below = metrics.Descent + metrics.Leading;
            Assert.Equal(font.Spacing, -metrics.Ascent + metrics.Descent + metrics.Leading, 2);
            Assert.True(Math.Abs(above - below) < 1,
                $"Above the capitals {above:0.##} px, below the baseline {below:0.##} px.");
        }
    }
}
