using System;
using System.IO;
using System.Runtime.InteropServices;
using FlickSnap.VideoSDK.Composition;
using FlickSnap.VideoSDK.Media;
using FFmpeg.AutoGen.Abstractions;
using Xunit;

namespace FlickSnap.VideoSDK.Tests
{
    // How pictures cross between YUV and RGB (YuvColor): the render writes BT.709 limited, each
    // decoder reads a frame with the matrix it is tagged with, and a thin coloured line keeps its
    // colour through the record-then-render round trip. Needs the FFmpeg natives (skips without).
    public class YuvColorTests
    {
        [Theory]
        [InlineData(AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084, AVColorPrimaries.AVCOL_PRI_BT709, AVColorSpace.AVCOL_SPC_BT709, true)]
        [InlineData(AVColorTransferCharacteristic.AVCOL_TRC_ARIB_STD_B67, AVColorPrimaries.AVCOL_PRI_BT709, AVColorSpace.AVCOL_SPC_BT709, true)]
        [InlineData(AVColorTransferCharacteristic.AVCOL_TRC_BT709, AVColorPrimaries.AVCOL_PRI_BT2020, AVColorSpace.AVCOL_SPC_BT709, true)]
        [InlineData(AVColorTransferCharacteristic.AVCOL_TRC_BT709, AVColorPrimaries.AVCOL_PRI_BT709, AVColorSpace.AVCOL_SPC_BT2020_NCL, true)]
        [InlineData(AVColorTransferCharacteristic.AVCOL_TRC_BT709, AVColorPrimaries.AVCOL_PRI_BT709, AVColorSpace.AVCOL_SPC_BT709, false)]
        [InlineData(AVColorTransferCharacteristic.AVCOL_TRC_UNSPECIFIED, AVColorPrimaries.AVCOL_PRI_UNSPECIFIED, AVColorSpace.AVCOL_SPC_UNSPECIFIED, false)]
        public unsafe void Hdr_and_wide_gamut_frames_are_tone_mapped(AVColorTransferCharacteristic transfer,
            AVColorPrimaries primaries, AVColorSpace space, bool expected)
        {
            AVFrame frame = default;
            frame.color_trc = transfer;
            frame.color_primaries = primaries;
            frame.colorspace = space;
            Assert.Equal(expected, YuvColor.NeedsToneMapping(&frame));
        }

        /// <summary>
        /// An HDR frame used to be refused by the export and read as if it were SDR by the preview.
        /// Both now take it through swscale's colour management: a grey ramp in PQ or HLG comes out
        /// as a different curve from the matrix-only reading, still running from black to white
        /// and never stepping down, in the decoders' own converter (render and preview alike).
        /// </summary>
        [Theory]
        [InlineData(AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084, false)]
        [InlineData(AVColorTransferCharacteristic.AVCOL_TRC_ARIB_STD_B67, false)]
        [InlineData(AVColorTransferCharacteristic.AVCOL_TRC_ARIB_STD_B67, true)]
        public unsafe void An_hdr_frame_is_tone_mapped_into_sdr(AVColorTransferCharacteristic transfer, bool display)
        {
            RequireFFmpeg();
            const int w = 64, h = 16;
            var src = ffmpeg.av_frame_alloc();
            try
            {
                src->format = (int)AVPixelFormat.AV_PIX_FMT_YUV420P10LE;
                src->width = w;
                src->height = h;
                src->color_primaries = AVColorPrimaries.AVCOL_PRI_BT2020;
                src->color_trc = transfer;
                src->colorspace = AVColorSpace.AVCOL_SPC_BT2020_NCL;
                src->color_range = AVColorRange.AVCOL_RANGE_MPEG;
                Assert.True(ffmpeg.av_frame_get_buffer(src, 0) >= 0);
                for (int y = 0; y < h; y++)
                {
                    var row = (ushort*)(src->data[0] + y * src->linesize[0]);
                    for (int x = 0; x < w; x++)
                        row[x] = (ushort)(64 + (940 - 64) * x / (w - 1)); // limited-range black to peak
                }
                for (uint plane = 1; plane < 3; plane++)
                {
                    for (int y = 0; y < h / 2; y++)
                    {
                        var row = (ushort*)(src->data[plane] + y * src->linesize[plane]);
                        for (int x = 0; x < w / 2; x++)
                            row[x] = 512; // neutral: a grey ramp
                    }
                }

                var mapped = ToBgra(src, w, h, display);

                // what reading it with its matrix alone gives (the preview did this before)
                src->color_primaries = AVColorPrimaries.AVCOL_PRI_BT709;
                src->color_trc = AVColorTransferCharacteristic.AVCOL_TRC_BT709;
                src->colorspace = AVColorSpace.AVCOL_SPC_BT709;
                var plain = ToBgra(src, w, h, display);

                int y0 = h / 2;
                byte Grey(byte[] px, int x) => px[(y0 * w + x) * 4 + 1];
                Assert.True(Grey(mapped, 0) <= 2, $"black came out {Grey(mapped, 0)}");
                Assert.True(Grey(mapped, w - 1) >= 250, $"the peak came out {Grey(mapped, w - 1)}");
                int differs = 0;
                for (int x = 1; x < w; x++)
                {
                    Assert.True(Grey(mapped, x) + 1 >= Grey(mapped, x - 1),
                        $"the ramp steps down at {x}: {Grey(mapped, x - 1)} then {Grey(mapped, x)}");
                    if (Math.Abs(Grey(mapped, x) - Grey(plain, x)) > 8)
                        differs++;
                }
                Assert.True(differs > w / 4, $"only {differs} of {w} pixels differ from the matrix-only reading");
            }
            finally
            {
                ffmpeg.av_frame_free(&src);
            }
        }

        private static unsafe byte[] ToBgra(AVFrame* frame, int w, int h, bool display)
        {
            var bgra = new byte[w * h * 4 + 64]; // swscale's SIMD slack past the last row
            using var converter = new BgraConverter(1, display);
            var pin = GCHandle.Alloc(bgra, GCHandleType.Pinned);
            try
            {
                converter.Convert(frame, pin.AddrOfPinnedObject(), w * 4, w, h);
            }
            finally
            {
                pin.Free();
            }
            return bgra;
        }

        private static void RequireFFmpeg() => Assert.SkipUnless(TestFFmpeg.Available, TestFFmpeg.SkipReason);

        // ------------------------------------------------------------------ the matrix guess

        [Theory]
        [InlineData(AVColorSpace.AVCOL_SPC_BT709, 320, 240, ffmpeg.SWS_CS_ITU709)]
        [InlineData(AVColorSpace.AVCOL_SPC_SMPTE170M, 1920, 1080, ffmpeg.SWS_CS_ITU601)]
        [InlineData(AVColorSpace.AVCOL_SPC_BT470BG, 1920, 1080, ffmpeg.SWS_CS_ITU601)]
        [InlineData(AVColorSpace.AVCOL_SPC_BT2020_NCL, 3840, 2160, ffmpeg.SWS_CS_BT2020)]
        [InlineData(AVColorSpace.AVCOL_SPC_UNSPECIFIED, 1920, 1080, ffmpeg.SWS_CS_ITU709)]
        [InlineData(AVColorSpace.AVCOL_SPC_UNSPECIFIED, 1280, 400, ffmpeg.SWS_CS_ITU709)] // a wide strip
        [InlineData(AVColorSpace.AVCOL_SPC_UNSPECIFIED, 600, 720, ffmpeg.SWS_CS_ITU709)]  // a tall one
        [InlineData(AVColorSpace.AVCOL_SPC_UNSPECIFIED, 640, 480, ffmpeg.SWS_CS_ITU601)]
        public void An_untagged_frame_is_read_the_way_players_read_it(AVColorSpace space, int w, int h, int expected)
        {
            Assert.Equal(expected, YuvColor.MatrixOf(space, w, h));
        }

        [Fact]
        public void Full_range_comes_from_the_tag_or_a_jpeg_format()
        {
            Assert.True(YuvColor.IsFullRange(AVColorRange.AVCOL_RANGE_JPEG, AVPixelFormat.AV_PIX_FMT_NV12));
            Assert.True(YuvColor.IsFullRange(AVColorRange.AVCOL_RANGE_UNSPECIFIED, AVPixelFormat.AV_PIX_FMT_YUVJ420P));
            Assert.False(YuvColor.IsFullRange(AVColorRange.AVCOL_RANGE_MPEG, AVPixelFormat.AV_PIX_FMT_NV12));
            Assert.False(YuvColor.IsFullRange(AVColorRange.AVCOL_RANGE_UNSPECIFIED, AVPixelFormat.AV_PIX_FMT_YUV420P));
        }

        // ------------------------------------------------------------------ the render's side

        /// <summary>The render's convert stage writes BT.709 limited range, the matrix the encoder
        /// tags the stream with, and tags each frame so.</summary>
        [Theory]
        [InlineData(200, 60, 30)]
        [InlineData(255, 0, 0)]
        [InlineData(30, 140, 220)]
        [InlineData(255, 255, 255)]
        [InlineData(0, 0, 0)]
        public unsafe void The_render_writes_bt709_limited(byte r, byte g, byte b)
        {
            RequireFFmpeg();
            const int w = 16, h = 16;
            using var nv12 = Encode(Solid(w, h, r, g, b), w, h);
            var (ey, eu, ev) = Bt709Limited(r, g, b);
            var (y, u, v) = Sample(nv12, w / 2, h / 2);
            Assert.True(Math.Abs(y - ey) <= 1 && Math.Abs(u - eu) <= 1 && Math.Abs(v - ev) <= 1,
                $"RGB ({r},{g},{b}) became YUV ({y},{u},{v}), expected BT.709 limited ({ey:F1},{eu:F1},{ev:F1})");

            Assert.Equal(AVColorSpace.AVCOL_SPC_BT709, nv12.Frame->colorspace);
            Assert.Equal(AVColorRange.AVCOL_RANGE_MPEG, nv12.Frame->color_range);
            Assert.Equal(AVColorPrimaries.AVCOL_PRI_BT709, nv12.Frame->color_primaries);
            Assert.Equal(AVColorTransferCharacteristic.AVCOL_TRC_BT709, nv12.Frame->color_trc);
        }

        // ------------------------------------------------------------------ the decoders' side

        /// <summary>A frame written with one matrix and tagged with it (or untagged, at a size whose
        /// guess is that matrix) reads back as the colour it was written from.</summary>
        [Theory]
        [InlineData(ffmpeg.SWS_CS_ITU709, false, AVColorSpace.AVCOL_SPC_BT709, AVColorRange.AVCOL_RANGE_MPEG, 64, 64)]
        [InlineData(ffmpeg.SWS_CS_ITU601, false, AVColorSpace.AVCOL_SPC_SMPTE170M, AVColorRange.AVCOL_RANGE_MPEG, 64, 64)]
        [InlineData(ffmpeg.SWS_CS_ITU709, true, AVColorSpace.AVCOL_SPC_BT709, AVColorRange.AVCOL_RANGE_JPEG, 64, 64)]
        [InlineData(ffmpeg.SWS_CS_ITU709, false, AVColorSpace.AVCOL_SPC_UNSPECIFIED, AVColorRange.AVCOL_RANGE_UNSPECIFIED, 1280, 720)]
        [InlineData(ffmpeg.SWS_CS_ITU601, false, AVColorSpace.AVCOL_SPC_UNSPECIFIED, AVColorRange.AVCOL_RANGE_UNSPECIFIED, 640, 480)]
        public unsafe void A_decoded_frame_is_read_with_its_own_matrix(int writtenMatrix, bool writtenFull,
            AVColorSpace tag, AVColorRange rangeTag, int w, int h)
        {
            RequireFFmpeg();
            foreach (var (r, g, b) in new (byte, byte, byte)[] { (200, 60, 30), (230, 20, 20), (30, 140, 220), (128, 128, 128) })
            {
                using var nv12 = EncodeWith(Solid(w, h, r, g, b), w, h, writtenMatrix, writtenFull);
                nv12.Frame->colorspace = tag;
                nv12.Frame->color_range = rangeTag;
                var bgra = Decode(nv12);
                int i = ((h / 2) * w + w / 2) * 4;
                Assert.True(Math.Abs(bgra[i + 2] - r) <= 2 && Math.Abs(bgra[i + 1] - g) <= 2 && Math.Abs(bgra[i] - b) <= 2,
                    $"({r},{g},{b}) written as matrix {writtenMatrix} (full {writtenFull}), tagged {tag}/{rangeTag} at " +
                    $"{w}x{h}, read back as ({bgra[i + 2]},{bgra[i + 1]},{bgra[i]})");
            }
        }

        // ------------------------------------------------------------------ the thin red line

        /// <summary>
        /// What the user sees: a 3 px red stroke on white (Draw on Screen ink) goes through two 4:2:0
        /// generations, the recording and the render. Box chroma down and point chroma up keep the
        /// stroke's middle exactly red and its surroundings exactly white, across or along the
        /// rows; only the pixel that shares a chroma block with the page is a mix, which 4:2:0
        /// cannot avoid. The old settings (swscale's defaults: BT.601 both ways, bilinear, the
        /// unscaled shortcut) are kept here as the yardstick.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public unsafe void A_thin_red_line_keeps_its_colour_through_record_and_render(bool vertical)
        {
            RequireFFmpeg();
            const int w = 64, h = 64, first = 29, width = 3; // starts on an odd pixel, as ink does
            var source = Solid(w, h, 255, 255, 255);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int across = vertical ? x : y;
                    if (across < first || across >= first + width)
                        continue;
                    int i = (y * w + x) * 4;
                    source[i] = 0;        // B
                    source[i + 1] = 0;    // G
                    source[i + 2] = 230;  // R
                }

            byte[] now = source, before = source;
            for (int generation = 0; generation < 2; generation++)
            {
                using (var nv12 = Encode(now, w, h))
                    now = Decode(nv12);
                using (var nv12 = EncodeLegacy(before, w, h))
                    before = DecodeLegacy(nv12);
            }

            int At(int across) => vertical ? ((h / 2) * w + across) * 4 : (across * w + w / 2) * 4;
            string Px(byte[] px, int across) { int i = At(across); return $"({px[i + 2]},{px[i + 1]},{px[i]})"; }

            long errorNow = Error(source, now), errorBefore = Error(source, before);
            Assert.True(errorNow * 3 < errorBefore,
                $"the picture is off by {errorNow} in total now, {errorBefore} with the old settings");

            // the stroke's middle and its far edge are still the ink, not pink or brown
            foreach (int across in new[] { first + 1, first + 2 })
            {
                int i = At(across);
                Assert.True(now[i + 2] >= 225 && now[i + 1] <= 5 && now[i] <= 5,
                    $"pixel {across} of the stroke came out {Px(now, across)} (the old settings: {Px(before, across)})");
            }

            // a pixel clear of the stroke's chroma blocks is the page again
            foreach (int across in new[] { first - 3, first + width + 1 })
            {
                int i = At(across);
                Assert.True(now[i] >= 253 && now[i + 1] >= 253 && now[i + 2] >= 253,
                    $"pixel {across}, beside the stroke, came out {Px(now, across)}");
            }
        }

        /// <summary>
        /// The preview shows its frames, so it interpolates the chroma across a colour edge the way
        /// a player does, rather than handing each 2x2 block its sample as is (which is right for
        /// the render, where the frame goes back into 4:2:0, but steps every red edge on screen).
        /// Away from the edge both read the same colours.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public unsafe void The_preview_blends_the_chroma_across_an_edge_the_render_keeps_it_square(bool vertical)
        {
            RequireFFmpeg();
            const int w = 64, h = 64, edge = 32; // on a chroma block boundary
            var source = Solid(w, h, 30, 30, 30);  // a dark window
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    if ((vertical ? x : y) < edge)
                    {
                        int i = (y * w + x) * 4;
                        source[i] = 40;        // B
                        source[i + 1] = 40;    // G
                        source[i + 2] = 223;   // R: Draw on Screen's red
                    }

            using var nv12 = Encode(source, w, h);
            var render = Decode(nv12);
            var preview = Decode(nv12, display: true);

            int At(int across) => vertical ? ((h / 2) * w + across) * 4 : (across * w + w / 2) * 4;
            string Px(byte[] px, int across) { int i = At(across); return $"({px[i + 2]},{px[i + 1]},{px[i]})"; }
            bool Near(byte[] px, int across, int r, int g, int b)
            {
                int i = At(across);
                return Math.Abs(px[i + 2] - r) <= 3 && Math.Abs(px[i + 1] - g) <= 3 && Math.Abs(px[i] - b) <= 3;
            }

            foreach (var px in new[] { render, preview })
            {
                Assert.True(Near(px, edge - 6, 223, 40, 40), $"the red side came out {Px(px, edge - 6)}");
                Assert.True(Near(px, edge + 5, 30, 30, 30), $"the dark side came out {Px(px, edge + 5)}");
            }

            // the render hands each block its own sample: a square step at the edge
            Assert.True(Near(render, edge - 1, 223, 40, 40), $"the render's last red pixel came out {Px(render, edge - 1)}");
            Assert.True(Near(render, edge, 30, 30, 30), $"the render's first dark pixel came out {Px(render, edge)}");

            // the preview blends: the colour eases across the edge instead of stepping
            int last = At(edge - 1), next = At(edge);
            Assert.True(preview[last + 2] < 215, $"the preview's last red pixel came out {Px(preview, edge - 1)}, unblended");
            Assert.True(preview[next + 2] > 40, $"the preview's first dark pixel came out {Px(preview, edge)}, unblended");
        }

        /// <summary>The preview decodes at a smaller size: the scaled path keeps the colours too.</summary>
        [Fact]
        public void A_frame_decoded_smaller_keeps_its_colours()
        {
            RequireFFmpeg();
            const int w = 1280, h = 720, dw = 640, dh = 360;
            using var nv12 = Encode(Solid(w, h, 200, 60, 30), w, h);
            using var converter = new BgraConverter(4);
            var bgra = new byte[dw * dh * 4 + 64];
            var pin = GCHandle.Alloc(bgra, GCHandleType.Pinned);
            try
            {
                unsafe { converter.Convert(nv12.Frame, pin.AddrOfPinnedObject(), dw * 4, dw, dh); }
            }
            finally
            {
                pin.Free();
            }
            int c = ((dh / 2) * dw + dw / 2) * 4;
            Assert.True(Math.Abs(bgra[c + 2] - 200) <= 2 && Math.Abs(bgra[c + 1] - 60) <= 2 && Math.Abs(bgra[c] - 30) <= 2,
                $"(200,60,30) came out ({bgra[c + 2]},{bgra[c + 1]},{bgra[c]}) at half size");
        }

        // ------------------------------------------------------------------ helpers

        [Fact]
        public void Thin_red_ink_survives_two_h264_generations()
        {
            RequireFFmpeg();
            const int w = 64, h = 64;
            byte[] pixels = Solid(w, h, 255, 255, 255);
            for (int y = 0; y < h; y++)
            {
                for (int x = 29; x < 32; x++)
                {
                    int i = (y * w + x) * 4;
                    pixels[i] = pixels[i + 1] = 0;
                    pixels[i + 2] = 230;
                }
            }

            string path = Path.Combine(Path.GetTempPath(), $"flicksnap-ink-{Guid.NewGuid():N}.mp4");
            try
            {
                for (int generation = 0; generation < 2; generation++)
                {
                    using (var writer = new Mp4Writer(path, new Mp4WriterOptions { Width = w, Height = h, FpsNum = 30 }))
                    {
                        var pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
                        try
                        {
                            writer.SubmitVideoFrame(pin.AddrOfPinnedObject(), w * 4, w, h, 0);
                            writer.Finish();
                        }
                        finally
                        {
                            pin.Free();
                        }
                    }

                    using var pool = new FrameBufferPool();
                    using var decoder = new SyncStreamDecoder(path, 0, pool);
                    Assert.True(decoder.DecodeNext(out _, out var frame, out int width, out int height, out int stride));
                    try
                    {
                        Assert.Equal((w, h), (width, height));
                        for (int y = 0; y < h; y++)
                            Marshal.Copy(frame.Address + y * stride, pixels, y * w * 4, w * 4);
                    }
                    finally
                    {
                        frame.Return();
                    }
                }

                int ink = (h / 2 * w + 30) * 4;
                int page = (h / 2 * w + 36) * 4;
                Assert.InRange(pixels[ink + 2], 210, 245);
                Assert.InRange(pixels[ink + 1], 0, 20);
                Assert.InRange(pixels[ink], 0, 20);
                for (int channel = 0; channel < 3; channel++)
                    Assert.InRange(pixels[page + channel], 240, 255);
            }
            finally
            {
                File.Delete(path);
            }
        }

        private static byte[] Solid(int w, int h, byte r, byte g, byte b)
        {
            var px = new byte[w * h * 4];
            for (int i = 0; i < px.Length; i += 4)
            {
                px[i] = b;
                px[i + 1] = g;
                px[i + 2] = r;
                px[i + 3] = 0xff;
            }
            return px;
        }

        private static (double Y, double U, double V) Bt709Limited(double r, double g, double b)
        {
            double ey = 0.2126 * r + 0.7152 * g + 0.0722 * b;
            double eu = (b - ey) / 1.8556;
            double ev = (r - ey) / 1.5748;
            return (16 + 219 * ey / 255, 128 + 224 * eu / 255, 128 + 224 * ev / 255);
        }

        private static unsafe (int Y, int U, int V) Sample(Nv12Frame frame, int x, int y)
        {
            var (luma, lumaStride) = frame.Plane(0);
            var (chroma, chromaStride) = frame.Plane(1);
            return (Marshal.ReadByte(luma + y * lumaStride + x),
                Marshal.ReadByte(chroma + (y / 2) * chromaStride + (x / 2) * 2),
                Marshal.ReadByte(chroma + (y / 2) * chromaStride + (x / 2) * 2 + 1));
        }

        /// <summary>Through the render's own convert stage.</summary>
        private static Nv12Frame Encode(byte[] bgra, int w, int h)
        {
            using var converter = new Nv12Converter(w, h, w, h, 1);
            var dst = new Nv12Frame(w, h);
            var pin = GCHandle.Alloc(bgra, GCHandleType.Pinned);
            try
            {
                converter.Convert(pin.AddrOfPinnedObject(), w * 4, dst);
            }
            finally
            {
                pin.Free();
            }
            return dst;
        }

        /// <summary>What the render did before: swscale's defaults (BT.601 limited, bilinear).</summary>
        private static Nv12Frame EncodeLegacy(byte[] bgra, int w, int h) =>
            Convert(bgra, w, h, SwsFlags.SWS_BILINEAR, matrix: null, full: false);

        /// <summary>Another encoder's output: <paramref name="matrix"/> and range of choice.</summary>
        private static Nv12Frame EncodeWith(byte[] bgra, int w, int h, int matrix, bool full) =>
            Convert(bgra, w, h, YuvColor.EncodeFlags, matrix, full);

        private static unsafe Nv12Frame Convert(byte[] bgra, int w, int h, SwsFlags flags, int? matrix, bool full)
        {
            var dst = new Nv12Frame(w, h);
            var sws = ffmpeg.sws_getContext(w, h, AVPixelFormat.AV_PIX_FMT_BGRA, w, h,
                AVPixelFormat.AV_PIX_FMT_NV12, (int)flags, null, null, null);
            Assert.True(sws != null, "sws_getContext failed");
            try
            {
                if (matrix is { } m)
                    Assert.True(ffmpeg.sws_setColorspaceDetails(sws, Coefficients(ffmpeg.SWS_CS_DEFAULT), 1,
                        Coefficients(m), full ? 1 : 0, 0, 1 << 16, 1 << 16) >= 0);
                Scale(sws, bgra, w * 4, h, dst.Frame);
            }
            finally
            {
                ffmpeg.sws_freeContext(sws);
            }
            return dst;
        }

        /// <summary>As the decoders do it: <see cref="BgraConverter"/>, sliced, reading the frame's
        /// tags.</summary>
        private static unsafe byte[] Decode(Nv12Frame frame, bool display = false)
        {
            int w = frame.Width, h = frame.Height;
            var bgra = new byte[w * h * 4 + 64]; // swscale's SIMD slack past the last row
            using var converter = new BgraConverter(4, display);
            var pin = GCHandle.Alloc(bgra, GCHandleType.Pinned);
            try
            {
                converter.Convert(frame.Frame, pin.AddrOfPinnedObject(), w * 4, w, h);
            }
            finally
            {
                pin.Free();
            }
            return bgra[..(w * h * 4)];
        }

        /// <summary>What the decoders did before: swscale's defaults (BT.601, bilinear, the unscaled
        /// shortcut), whatever the frame's tags say.</summary>
        private static unsafe byte[] DecodeLegacy(Nv12Frame frame)
        {
            int w = frame.Width, h = frame.Height;
            var bgra = new byte[w * h * 4];
            var sws = ffmpeg.sws_getContext(w, h, AVPixelFormat.AV_PIX_FMT_NV12, w, h,
                AVPixelFormat.AV_PIX_FMT_BGRA, (int)SwsFlags.SWS_BILINEAR, null, null, null);
            Assert.True(sws != null, "sws_getContext failed");
            try
            {
                fixed (byte* dst = bgra)
                {
                    var srcData = new byte*[4];
                    var srcStride = new int[4];
                    for (uint i = 0; i < 4; i++)
                    {
                        srcData[i] = frame.Frame->data[i];
                        srcStride[i] = frame.Frame->linesize[i];
                    }
                    Assert.Equal(h, ffmpeg.sws_scale(sws, srcData, srcStride, 0, h,
                        new[] { dst, null, null, null }, new[] { w * 4, 0, 0, 0 }));
                }
            }
            finally
            {
                ffmpeg.sws_freeContext(sws);
            }
            return bgra;
        }

        private static unsafe void Scale(SwsContext* sws, byte[] bgra, int rowBytes, int h, AVFrame* dst)
        {
            fixed (byte* src = bgra)
            {
                var dstData = new byte*[4];
                var dstStride = new int[4];
                for (uint i = 0; i < 4; i++)
                {
                    dstData[i] = dst->data[i];
                    dstStride[i] = dst->linesize[i];
                }
                Assert.Equal(h, ffmpeg.sws_scale(sws, new[] { src, null, null, null }, new[] { rowBytes, 0, 0, 0 },
                    0, h, dstData, dstStride));
            }
        }

        private static unsafe int4 Coefficients(int matrix)
        {
            int* table = ffmpeg.sws_getCoefficients(matrix);
            var c = new int4();
            for (uint i = 0; i < 4; i++)
                c[i] = table[i];
            return c;
        }

        private static long Error(byte[] a, byte[] b)
        {
            long sum = 0;
            for (int i = 0; i < a.Length; i += 4)
                for (int c = 0; c < 3; c++)
                    sum += Math.Abs(a[i + c] - b[i + c]);
            return sum;
        }
    }
}
