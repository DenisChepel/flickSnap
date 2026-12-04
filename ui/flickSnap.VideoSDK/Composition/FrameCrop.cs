using System;
using FlickSnap.VideoSDK.Model;

namespace FlickSnap.VideoSDK.Composition
{
    /// <summary>The part of the output canvas that becomes the video, in canvas pixels: the
    /// canvas itself when there is no frame crop.</summary>
    public readonly record struct FrameWindow(int X, int Y, int Width, int Height);

    /// <summary>
    /// The frame crop (<see cref="OutputSettings.Crop"/>) as pixels. The project is still composed
    /// on its whole canvas; the window is the region of that canvas the render encodes and the
    /// preview shows, so cropping cuts the composed picture without moving or rescaling anything.
    /// </summary>
    public static class FrameCrop
    {
        /// <summary>Whether <paramref name="crop"/> cuts nothing (null or all zero).</summary>
        public static bool IsEmpty(CropRect crop) =>
            crop == null || (crop.Left == 0 && crop.Top == 0 && crop.Right == 0 && crop.Bottom == 0);

        /// <summary>
        /// The window of <paramref name="output"/>'s canvas that is kept. Without a crop it is the
        /// whole canvas, exactly as before. With one, both sides of each axis are rounded to whole
        /// pixels and the kept length is made even (H.264 4:2:0 wants even dimensions), giving the
        /// spare pixel to the far side; at least 2x2 is always kept.
        /// </summary>
        public static FrameWindow Resolve(OutputSettings output)
        {
            ArgumentNullException.ThrowIfNull(output);

            int width = output.WidthPx;
            int height = output.HeightPx;
            var crop = output.Crop;
            if (IsEmpty(crop) || width <= 0 || height <= 0)
                return new FrameWindow(0, 0, width, height);

            var (x, w) = Axis(width, crop.Left, crop.Right);
            var (y, h) = Axis(height, crop.Top, crop.Bottom);
            return new FrameWindow(x, y, w, h);
        }

        private static (int Start, int Length) Axis(int size, double near, double far)
        {
            near = Inset(near);
            far = Inset(far);
            if (near + far > Project.MaxFrameCropSum)
            {
                double scale = Project.MaxFrameCropSum / (near + far);
                near *= scale;
                far *= scale;
            }

            int start = (int)Math.Round(near * size);
            int end = size - (int)Math.Round(far * size);
            int length = end - start;
            length -= length & 1;
            length = Math.Min(size, Math.Max(2, length));
            start = Math.Clamp(start, 0, size - length);
            return (start, length);
        }

        private static double Inset(double value) =>
            double.IsFinite(value) ? Math.Clamp(value, 0, Project.MaxFrameCropSum) : 0;
    }
}
