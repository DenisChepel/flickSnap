using System;
using FFmpeg.AutoGen.Abstractions;

namespace FlickSnap.VideoSDK.Media
{
    /// <summary>
    /// The one place that decides how swscale moves pictures between YUV and RGB: the matrix and
    /// range a decoded frame is read with, the matrix and range the render writes, and the scaler
    /// flags on both sides. Decoders and the render's convert stage all come here, so a picture
    /// read and written again keeps its colours.
    ///
    /// <para><b>Matrix.</b> A decoded frame is read with the matrix and range it is tagged with
    /// (OBS tags its recordings BT.709 limited). An untagged frame gets the convention players
    /// use: BT.709 from 1280 wide or 720 high up, BT.601 below. The render writes BT.709 limited
    /// and tags the stream so (<see cref="TagEncoder"/>), which is what players assume for HD
    /// anyway. swscale's own default is BT.601 for everything, so a BT.709 recording decoded
    /// that way loses saturation (clipped green in a strong red) and its hue drifts.</para>
    ///
    /// <para><b>Chroma.</b> 4:2:0 keeps one colour sample per 2x2 block, and the picture is
    /// mostly screen content: thin, saturated strokes (Draw on Screen ink, shapes, text) on flat
    /// backgrounds. Red suffers most, because it carries little luma and so lives almost
    /// entirely in the halved chroma. What keeps such a stroke's colour through a recording and a
    /// render is the box: each block's chroma is the mean of its four pixels (<c>SWS_AREA</c>,
    /// which is also what OBS's own NV12 conversion takes) and is given back to those same four
    /// pixels unchanged (<c>SWS_POINT</c>). Smoother filters (bilinear up or down) spread each
    /// sample over its neighbours' pixels, and after two generations a 3 px red line comes back
    /// brown, at about 60% of its saturation. <c>SWS_ACCURATE_RND</c> with
    /// <c>SWS_FULL_CHR_H_INT</c> replaces swscale's unscaled YUV-to-RGB shortcut, whose rounding
    /// turns white into 251 grey.</para>
    ///
    /// <para><b>Shown, not encoded again.</b> The box is right only for a frame that goes back
    /// into 4:2:0: on screen its 2x2 colour blocks show as steps along every saturated edge (red
    /// ink on a dark window reads as pixelated). A player interpolates the chroma between
    /// samples instead, so the preview does too (<see cref="DisplayFlags"/>), and it looks like
    /// the rendered file played back. A resized picture takes the same flags: point sampling
    /// would alias its luma.</para>
    /// </summary>
    internal static unsafe class YuvColor
    {
        /// <summary>The flags for decoded YUV to BGRA at the frame's own size, for a frame that is
        /// composed and encoded again (the render): the box chroma, given back unchanged.</summary>
        public const SwsFlags DecodeFlags =
            SwsFlags.SWS_POINT | SwsFlags.SWS_FULL_CHR_H_INT | SwsFlags.SWS_ACCURATE_RND;

        /// <summary>The flags for decoded YUV to BGRA that is shown (the preview), or drawn at
        /// another size: chroma and luma interpolated, as a player does.</summary>
        public const SwsFlags DisplayFlags =
            SwsFlags.SWS_BILINEAR | SwsFlags.SWS_FULL_CHR_H_INT | SwsFlags.SWS_ACCURATE_RND;

        /// <summary>The flags for the render's BGRA to NV12, at the output size or scaled down to
        /// it (an area average there too).</summary>
        public const SwsFlags EncodeFlags = SwsFlags.SWS_AREA | SwsFlags.SWS_ACCURATE_RND;

        /// <summary>swscale's <c>SWS_CS_*</c> value for the matrix the render writes.</summary>
        public const int OutputMatrix = ffmpeg.SWS_CS_ITU709;

        /// <summary>
        /// The <c>SWS_CS_*</c> matrix a frame of <paramref name="space"/> is read with, guessing
        /// from its size when it is untagged (see the class remarks).
        /// </summary>
        public static int MatrixOf(AVColorSpace space, int width, int height) => space switch
        {
            AVColorSpace.AVCOL_SPC_BT709 => ffmpeg.SWS_CS_ITU709,
            AVColorSpace.AVCOL_SPC_BT470BG or AVColorSpace.AVCOL_SPC_SMPTE170M => ffmpeg.SWS_CS_ITU601,
            AVColorSpace.AVCOL_SPC_FCC => ffmpeg.SWS_CS_FCC,
            AVColorSpace.AVCOL_SPC_SMPTE240M => ffmpeg.SWS_CS_SMPTE240M,
            AVColorSpace.AVCOL_SPC_BT2020_NCL or AVColorSpace.AVCOL_SPC_BT2020_CL => ffmpeg.SWS_CS_BT2020,
            _ => width >= 1280 || height >= 720 ? ffmpeg.SWS_CS_ITU709 : ffmpeg.SWS_CS_ITU601,
        };

        /// <summary>Whether a frame's luma runs 0 to 255 rather than 16 to 235: tagged so, or one
        /// of the deprecated JPEG pixel formats, which swscale treats as full range itself.</summary>
        public static bool IsFullRange(AVColorRange range, AVPixelFormat format) =>
            range == AVColorRange.AVCOL_RANGE_JPEG
            || format is AVPixelFormat.AV_PIX_FMT_YUVJ420P or AVPixelFormat.AV_PIX_FMT_YUVJ422P
                or AVPixelFormat.AV_PIX_FMT_YUVJ444P or AVPixelFormat.AV_PIX_FMT_YUVJ440P
                or AVPixelFormat.AV_PIX_FMT_YUVJ411P;

        /// <summary>
        /// Points <paramref name="sws"/> (a YUV to BGRA context) at <paramref name="frame"/>'s matrix
        /// and range. <paramref name="state"/> remembers what the context was last set to, so the
        /// tables are only rebuilt when the context or the frame's colours change. A non-YUV frame
        /// (an RGB source) is left to swscale.
        /// </summary>
        public static void ApplyDecode(SwsContext* sws, AVFrame* frame, ref State state)
        {
            if (sws == null || frame == null)
                return;

            var format = (AVPixelFormat)frame->format;
            var desc = ffmpeg.av_pix_fmt_desc_get(format);
            if (desc == null || (desc->flags & ffmpeg.AV_PIX_FMT_FLAG_RGB) != 0)
                return;

            int matrix = MatrixOf(frame->colorspace, frame->width, frame->height);
            bool full = IsFullRange(frame->color_range, format);
            // the size and format are in the key because a context rebuilt for a new source (as
            // sws_getCachedContext does) can come back at the same address
            var next = new State((IntPtr)sws, format, frame->width, frame->height, matrix, full);
            if (state == next)
                return;

            int ret = Set(sws, matrix, full, ffmpeg.SWS_CS_DEFAULT, dstFullRange: true);
            // Gray and gray/alpha formats have no chroma matrix to configure.
            if (ret < 0 && desc->nb_components >= 3)
                throw new InvalidOperationException("sws_setColorspaceDetails: " + FFmpegLoader.ErrorToString(ret));
            state = next;
        }

        /// <summary>Points <paramref name="sws"/> (a BGRA to YUV context) at the render's output:
        /// full-range RGB in, BT.709 limited out. A refusal throws: the render would otherwise
        /// write colours its own tags misdescribe.</summary>
        public static void ApplyEncode(SwsContext* sws)
        {
            int ret = Set(sws, ffmpeg.SWS_CS_DEFAULT, srcFullRange: true, OutputMatrix, dstFullRange: false);
            if (ret < 0)
                throw new InvalidOperationException("sws_setColorspaceDetails: " + FFmpegLoader.ErrorToString(ret));
        }

        /// <summary>
        /// Whether a frame is HDR (PQ or HLG) or BT.2020 wide gamut. Read with its matrix alone,
        /// as an SDR frame is, it comes out flat and washed out, so it goes through swscale's
        /// colour management instead (<see cref="ToneMapIntent"/>), which tone-maps and
        /// gamut-maps it into the SDR BT.709 the compositor works in (<see cref="TagSdrBgra"/>).
        /// </summary>
        public static bool NeedsToneMapping(AVFrame* frame) =>
            frame->color_trc is AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084
                or AVColorTransferCharacteristic.AVCOL_TRC_ARIB_STD_B67
            || frame->color_primaries is AVColorPrimaries.AVCOL_PRI_BT2020
            || frame->colorspace is AVColorSpace.AVCOL_SPC_BT2020_CL or AVColorSpace.AVCOL_SPC_BT2020_NCL;

        /// <summary>How swscale maps an HDR or wide-gamut frame into SDR: perceptually, which
        /// compresses highlights and out-of-gamut colours rather than clipping them.</summary>
        public const SwsIntent ToneMapIntent = SwsIntent.SWS_INTENT_PERCEPTUAL;

        /// <summary>Tags a BGRA destination as what an SDR BT.709 frame decodes to (its own
        /// primaries and transfer, full range RGB): the target swscale's colour management maps a
        /// <see cref="NeedsToneMapping"/> frame into.</summary>
        public static void TagSdrBgra(AVFrame* frame)
        {
            frame->color_primaries = AVColorPrimaries.AVCOL_PRI_BT709;
            frame->color_trc = AVColorTransferCharacteristic.AVCOL_TRC_BT709;
            frame->colorspace = AVColorSpace.AVCOL_SPC_RGB;
            frame->color_range = AVColorRange.AVCOL_RANGE_JPEG;
        }

        /// <summary>Tags an encoder's stream as what <see cref="ApplyEncode"/> writes.</summary>
        public static void TagEncoder(AVCodecContext* ctx)
        {
            ctx->color_primaries = AVColorPrimaries.AVCOL_PRI_BT709;
            ctx->color_trc = AVColorTransferCharacteristic.AVCOL_TRC_BT709;
            ctx->colorspace = AVColorSpace.AVCOL_SPC_BT709;
            ctx->color_range = AVColorRange.AVCOL_RANGE_MPEG;
        }

        /// <summary>Tags a frame the render hands the encoder, so nothing downstream reads it with
        /// another matrix.</summary>
        public static void TagFrame(AVFrame* frame)
        {
            frame->color_primaries = AVColorPrimaries.AVCOL_PRI_BT709;
            frame->color_trc = AVColorTransferCharacteristic.AVCOL_TRC_BT709;
            frame->colorspace = AVColorSpace.AVCOL_SPC_BT709;
            frame->color_range = AVColorRange.AVCOL_RANGE_MPEG;
        }

        private static int Set(SwsContext* sws, int srcMatrix, bool srcFullRange, int dstMatrix, bool dstFullRange)
        {
            // brightness 0, contrast and saturation 1.0 in 16.16 fixed point: the values swscale
            // starts with, which sws_setColorspaceDetails otherwise overwrites
            const int unity = 1 << 16;
            return ffmpeg.sws_setColorspaceDetails(sws,
                Coefficients(srcMatrix), srcFullRange ? 1 : 0,
                Coefficients(dstMatrix), dstFullRange ? 1 : 0,
                0, unity, unity);
        }

        /// <summary>swscale's four coefficients for an <c>SWS_CS_*</c> matrix, as the binding's
        /// by-value array (swscale copies them).</summary>
        private static int4 Coefficients(int matrix)
        {
            int* table = ffmpeg.sws_getCoefficients(matrix);
            var coefficients = new int4();
            for (uint i = 0; i < 4; i++)
                coefficients[i] = table[i];
            return coefficients;
        }

        /// <summary>What a context was last pointed at, and for which source; <c>default</c> for a
        /// context never set.</summary>
        public readonly record struct State(IntPtr Context, AVPixelFormat Format, int Width, int Height,
            int Matrix, bool FullRange);
    }
}
