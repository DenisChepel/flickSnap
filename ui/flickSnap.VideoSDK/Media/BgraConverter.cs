using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen.Abstractions;

namespace FlickSnap.VideoSDK.Media
{
    /// <summary>
    /// Decoded frame → BGRA (with scaling when the sizes differ) on a slice-threaded swscale
    /// context, the decoders' convert step and the mirror of <see cref="Nv12Converter"/>. The frame
    /// is read with its own tagged matrix and its chroma is reconstructed with
    /// <see cref="YuvColor.DecodeFlags"/> for a frame the render encodes again, or with
    /// <see cref="YuvColor.DisplayFlags"/> for one that is shown or resized, which costs swscale
    /// its unscaled SIMD shortcut; the slices win that
    /// back and more (measured at 3840x2160: 11.6 ms for the old single-threaded shortcut, 21 ms
    /// for these flags on one thread, 5.2 ms on eight).
    ///
    /// <para>The context is built on the first frame and rebuilt only when the source size or
    /// format or the destination size changes. Threading only works through
    /// <c>sws_scale_frame</c>, so the caller's memory is wrapped in an <c>AVBufferRef</c> with a
    /// no-op free for the duration of the call, as <see cref="Nv12Converter"/> does for its
    /// source.</para>
    ///
    /// <para>An HDR or BT.2020 frame (<see cref="YuvColor.NeedsToneMapping"/>) takes a second
    /// context set up through the frame API instead: swscale then reads the frame's primaries,
    /// transfer and mastering metadata and tone-maps it into SDR BT.709, which the matrix-only
    /// context above cannot. It costs several times as much (about 38 ms for a 3840x2160 HLG frame
    /// on eight slices), so only such frames pay it.</para>
    /// Not thread-safe: one converter per decoder.
    /// </summary>
    internal sealed unsafe class BgraConverter : IDisposable
    {
        private SwsContext* _sws;
        private SwsContext* _toneMap; // the frame-API context for HDR and wide-gamut frames
        private SwsFlags _toneMapFlags;
        private AVFrame* _dst; // reusable wrapper over the caller's memory (no planes of its own)
        private YuvColor.State _color;
        private int _srcWidth, _srcHeight, _dstWidth, _dstHeight;
        private AVPixelFormat _srcFormat = AVPixelFormat.AV_PIX_FMT_NONE;
        private bool _disposed;

        /// <summary>What a decoder takes: up to 4 slices (7.5 ms for a 3840x2160 frame), since a
        /// project decodes several streams at once beside the render's own converter and encoder.</summary>
        public static int DecoderThreads => Math.Min(4, Nv12Converter.DefaultThreads);

        /// <param name="threads">Slice threads; 0 selects <see cref="DecoderThreads"/>.</param>
        /// <param name="display">The frames are shown (the preview) rather than composed into a
        /// render: their chroma is interpolated as a player would (<see cref="YuvColor"/>).</param>
        public BgraConverter(int threads = 0, bool display = false)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(threads);
            Threads = threads == 0 ? DecoderThreads : threads;
            Display = display;
        }

        /// <summary>Slice threads in use.</summary>
        public int Threads { get; }

        /// <summary>Whether the frames are converted for the screen (see the constructor).</summary>
        public bool Display { get; }

        /// <summary>
        /// Converts <paramref name="src"/> into <paramref name="dstWidth"/> x
        /// <paramref name="dstHeight"/> BGRA at <paramref name="dst"/>, rows of
        /// <paramref name="rowBytes"/> bytes. The memory is only written, and only for the duration
        /// of the call; it must hold what <see cref="Playback.FrameBufferPool"/> sizes for the
        /// width (swscale writes rows in SIMD-wide blocks).
        /// </summary>
        public void Convert(AVFrame* src, IntPtr dst, int rowBytes, int dstWidth, int dstHeight)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (src == null)
                throw new ArgumentNullException(nameof(src));
            if (dst == IntPtr.Zero)
                throw new ArgumentNullException(nameof(dst));
            if (src->width <= 0 || src->height <= 0)
                throw new ArgumentException($"Source frame is {src->width}x{src->height}.", nameof(src));
            if (dstWidth <= 0 || dstHeight <= 0)
                throw new ArgumentOutOfRangeException(nameof(dstWidth), $"Destination size {dstWidth}x{dstHeight} is not positive.");
            if (rowBytes < dstWidth * 4)
                throw new ArgumentOutOfRangeException(nameof(rowBytes), $"rowBytes {rowBytes} is smaller than {dstWidth}*4.");

            if (YuvColor.NeedsToneMapping(src))
            {
                ConvertToneMapped(src, dst, rowBytes, dstWidth, dstHeight);
                return;
            }

            var format = (AVPixelFormat)src->format;
            if (_sws == null || format != _srcFormat || src->width != _srcWidth || src->height != _srcHeight
                || dstWidth != _dstWidth || dstHeight != _dstHeight)
                Rebuild(format, src->width, src->height, dstWidth, dstHeight);

            YuvColor.ApplyDecode(_sws, src, ref _color);

            WrapDestination(dst, rowBytes, dstWidth, dstHeight);
            try
            {
                Check(ffmpeg.sws_scale_frame(_sws, _dst, src), "sws_scale_frame");
            }
            finally
            {
                ffmpeg.av_frame_unref(_dst); // drops the wrapper; the caller's memory is untouched
            }
        }

        /// <summary>The <see cref="YuvColor.NeedsToneMapping"/> path: no <c>sws_init_context</c>,
        /// so <c>sws_scale_frame</c> sets the context up from the two frames' tags itself (and again
        /// whenever they change).</summary>
        private void ConvertToneMapped(AVFrame* src, IntPtr dst, int rowBytes, int dstWidth, int dstHeight)
        {
            FFmpegLoader.EnsureInitialized();
            bool resized = src->width != dstWidth || src->height != dstHeight;
            var flags = resized || Display ? YuvColor.DisplayFlags : YuvColor.DecodeFlags;
            if (_toneMap != null && flags != _toneMapFlags)
            {
                ffmpeg.sws_freeContext(_toneMap);
                _toneMap = null;
            }

            if (_toneMap == null)
            {
                var sws = ffmpeg.sws_alloc_context();
                if (sws == null)
                    throw new InvalidOperationException("Could not allocate the tone-mapping scaler.");
                try
                {
                    Check(ffmpeg.av_opt_set_int(sws, "sws_flags", (int)flags, 0), "sws_flags");
                    Check(ffmpeg.av_opt_set_int(sws, "threads", Threads, 0), "threads");
                    Check(ffmpeg.av_opt_set_int(sws, "intent", (int)YuvColor.ToneMapIntent, 0), "intent");
                }
                catch
                {
                    ffmpeg.sws_freeContext(sws);
                    throw;
                }
                _toneMap = sws;
                _toneMapFlags = flags;
            }

            EnsureDestinationFrame();
            WrapDestination(dst, rowBytes, dstWidth, dstHeight);
            YuvColor.TagSdrBgra(_dst);
            try
            {
                Check(ffmpeg.sws_scale_frame(_toneMap, _dst, src), "sws_scale_frame (tone mapping)");
            }
            finally
            {
                ffmpeg.av_frame_unref(_dst);
            }
        }

        private void EnsureDestinationFrame()
        {
            if (_dst != null)
                return;
            _dst = ffmpeg.av_frame_alloc();
            if (_dst == null)
                throw new InvalidOperationException("Could not allocate the scaler's destination frame.");
        }

        private void WrapDestination(IntPtr dst, int rowBytes, int dstWidth, int dstHeight)
        {
            ulong size = (ulong)rowBytes * (ulong)(dstHeight - 1) + (ulong)dstWidth * 4;
            var wrapper = ffmpeg.av_buffer_create((byte*)dst, size, NoopFree, null, 0);
            if (wrapper == null)
                throw new InvalidOperationException("Could not wrap the destination memory.");
            _dst->buf[0] = wrapper;
            _dst->data[0] = (byte*)dst;
            _dst->linesize[0] = rowBytes;
            _dst->format = (int)AVPixelFormat.AV_PIX_FMT_BGRA;
            _dst->width = dstWidth;
            _dst->height = dstHeight;
        }

        private void Rebuild(AVPixelFormat format, int srcWidth, int srcHeight, int dstWidth, int dstHeight)
        {
            FFmpegLoader.EnsureInitialized();
            FreeContext();
            _color = default;

            bool resized = srcWidth != dstWidth || srcHeight != dstHeight;
            var flags = resized || Display ? YuvColor.DisplayFlags : YuvColor.DecodeFlags;
            _sws = ffmpeg.sws_alloc_context();
            if (_sws == null)
                throw new InvalidOperationException("Could not allocate the BGRA scaler.");
            try
            {
                Check(ffmpeg.av_opt_set_int(_sws, "srcw", srcWidth, 0), "srcw");
                Check(ffmpeg.av_opt_set_int(_sws, "srch", srcHeight, 0), "srch");
                Check(ffmpeg.av_opt_set_int(_sws, "src_format", (int)format, 0), "src_format");
                Check(ffmpeg.av_opt_set_int(_sws, "dstw", dstWidth, 0), "dstw");
                Check(ffmpeg.av_opt_set_int(_sws, "dsth", dstHeight, 0), "dsth");
                Check(ffmpeg.av_opt_set_int(_sws, "dst_format", (int)AVPixelFormat.AV_PIX_FMT_BGRA, 0), "dst_format");
                Check(ffmpeg.av_opt_set_int(_sws, "sws_flags", (int)flags, 0), "sws_flags");
                Check(ffmpeg.av_opt_set_int(_sws, "threads", Threads, 0), "threads");
                Check(ffmpeg.sws_init_context(_sws, null, null), "sws_init_context for format " + format);
                EnsureDestinationFrame();
            }
            catch
            {
                FreeContext();
                throw;
            }

            _srcFormat = format;
            _srcWidth = srcWidth;
            _srcHeight = srcHeight;
            _dstWidth = dstWidth;
            _dstHeight = dstHeight;
        }

        // The wrapper never owns the memory it points at.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NoopFreeImpl(void* opaque, byte* data)
        {
        }

        private static readonly av_buffer_create_free_func NoopFree = new av_buffer_create_free_func
        {
            Pointer = (IntPtr)(delegate* unmanaged[Cdecl]<void*, byte*, void>)&NoopFreeImpl,
        };

        private static void Check(int error, string what)
        {
            if (error < 0)
                throw new InvalidOperationException($"{what}: {FFmpegLoader.ErrorToString(error)}");
        }

        private void FreeContext()
        {
            if (_sws != null)
            {
                ffmpeg.sws_freeContext(_sws);
                _sws = null;
            }
            _srcFormat = AVPixelFormat.AV_PIX_FMT_NONE;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            FreeContext();
            if (_toneMap != null)
            {
                ffmpeg.sws_freeContext(_toneMap);
                _toneMap = null;
            }
            if (_dst != null)
            {
                var f = _dst;
                ffmpeg.av_frame_free(&f);
                _dst = null;
            }
        }
    }
}
