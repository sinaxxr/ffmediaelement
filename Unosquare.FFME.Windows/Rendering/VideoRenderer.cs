namespace Unosquare.FFME.Rendering
{
    using Common;
    using Container;
    using Diagnostics;
    using Engine;
    using FFmpeg.AutoGen;
    using Platform;
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Runtime.CompilerServices;
    using System.Threading.Tasks;
    using System.Windows.Media;
    using System.Windows.Media.Imaging;
    using System.Windows.Threading;

    /// <summary>
    /// Provides Video Image Rendering via a WPF Writable Bitmap.
    /// </summary>
    /// <seealso cref="IMediaRenderer" />
    internal sealed class VideoRenderer : VideoRendererBase
    {
        #region Private State

        /// <summary>
        /// How long to wait before trying a busy bitmap again.
        /// </summary>
        private const int BusyBitmapRetryMilliseconds = 5;

        /// <summary>
        /// Contains an equivalence lookup of FFmpeg pixel format and WPF pixel formats.
        /// </summary>
        private static readonly Dictionary<AVPixelFormat, PixelFormat> MediaPixelFormats = new()
        {
            { AVPixelFormat.AV_PIX_FMT_BGR0, PixelFormats.Bgr32 },
            { AVPixelFormat.AV_PIX_FMT_BGRA, PixelFormats.Bgra32 }
        };

        /// <summary>
        /// Guards the end of a rendering cycle against a picture arriving at that moment.
        /// </summary>
        private readonly object NextFrameLock = new();

        /// <summary>
        /// The bitmap that is presented to the user.
        /// </summary>
        private WriteableBitmap m_TargetBitmap;

        /// <summary>
        /// The reference to a bitmap data bound to the target bitmap.
        /// </summary>
        private BitmapDataBuffer TargetBitmapData;

        /// <summary>
        /// Set once the media closes, so a frame waiting for a busy bitmap is dropped.
        /// </summary>
        private volatile bool IsClosed;

        /// <summary>
        /// The newest picture sent while another one was on its way to the bitmap.
        /// </summary>
        private VideoBlock NextBlock;

        /// <summary>
        /// The clock position of <see cref="NextBlock"/>.
        /// </summary>
        private TimeSpan NextClockPosition;

        #endregion

        #region Constructors

        /// <summary>
        /// Initializes a new instance of the <see cref="VideoRenderer"/> class.
        /// </summary>
        /// <param name="mediaCore">The core media element.</param>
        public VideoRenderer(MediaEngine mediaCore)
            : base(mediaCore)
        {
            // Check that the renderer supports the passed in Pixel format
            if (MediaPixelFormats.ContainsKey(Constants.VideoPixelFormat) == false)
                throw new NotSupportedException($"Unable to get equivalent pixel format from source: {Constants.VideoPixelFormat}");
        }

        #endregion

        #region Properties

        /// <summary>
        /// Gets or sets the target bitmap.
        /// </summary>
        private WriteableBitmap TargetBitmap
        {
            get
            {
                return m_TargetBitmap;
            }
            set
            {
                m_TargetBitmap = value;
                TargetBitmapData = m_TargetBitmap != null
                    ? new BitmapDataBuffer(m_TargetBitmap)
                    : null;

                MediaElement.VideoView.Source = m_TargetBitmap;
            }
        }

        #endregion

        #region MediaRenderer Methods

        /// <inheritdoc />
        public override void Render(MediaBlock mediaBlock, TimeSpan clockPosition)
        {
            // The engine sends each picture once. When one arrives while another is on its way to
            // the bitmap, the newer one takes its place. Dropped, it left a paused video that was
            // sent to two places in quick succession on the wrong picture for good.
            lock (NextFrameLock)
            {
                NextBlock = IsRenderingInProgress ? mediaBlock as VideoBlock : null;
                NextClockPosition = clockPosition;
                if (NextBlock != null) return;
            }

            var block = BeginRenderingCycle(mediaBlock);
            if (block == null) return;

            PostVideoFrame(block, clockPosition);
        }

        /// <inheritdoc />
        public override void OnClose()
        {
            IsClosed = true;
            base.OnClose();
        }

        #endregion

        protected override ImageSource GetOwnedVideoSource() => m_TargetBitmap;

        /// <summary>
        /// Posts — does not send — the bitmap update to the UI thread.
        /// </summary>
        /// <param name="block">The block holding the picture.</param>
        /// <param name="clockPosition">The clock position.</param>
        private void PostVideoFrame(VideoBlock block, TimeSpan clockPosition)
        {
            // A synchronous Invoke here parked this worker (the engine's
            // Highest-priority quantum thread) for the entire UI round-trip,
            // so any UI stall froze the whole render loop: audio feeding,
            // clock updates, and end-of-media detection included. With many
            // elements, all their render workers convoyed on the single
            // dispatcher. IsRenderingInProgress — cleared by
            // FinishRenderingCycle in the finally below — keeps at most one
            // update in flight per renderer, so the dispatcher queue cannot
            // flood. Block lifetime stays safe: TryWriteVideoFrameBuffer
            // re-checks disposal and takes the block's reader lock when the
            // delegate actually runs.
            // The write itself waits for WPF's next frame. Written between frames, a picture made
            // WPF run a second render pass for the same screen refresh: 7.8 late frames a second
            // against 3.9 while other things on the screen moved.
            var operation = VideoDispatcher?.InvokeAsync(() => FrameTick.Post(Write), DispatcherPriority.Render);

            void Write()
            {
                var result = VideoWriteResult.Skipped;
                var probe = VideoWriteProbe.Observer;
                var startTime = probe == null ? 0 : Stopwatch.GetTimestamp();
                TakeNextFrame(ref block, ref clockPosition);
                try
                {
                    // Prepare and write frame data, unless the picture is held (HoldVideoFrame):
                    // a held bitmap stays untouched so caches above it stay valid.
                    if (MediaElement?.HoldVideoFrame == true)
                        result = VideoWriteResult.Held;
                    else if (!IsClosed && PrepareVideoFrameBuffer(block))
                        result = TryWriteVideoFrameBuffer(block, clockPosition);
                }
                catch (Exception ex)
                {
                    this.LogError(Aspects.VideoRenderer, $"{nameof(VideoRenderer)}.{nameof(Render)} bitmap failed.", ex);
                }
                finally
                {
                    probe?.Invoke(Stopwatch.GetElapsedTime(startTime), result);

                    // WPF has not finished copying the previous picture. Stay in this rendering
                    // cycle and come back shortly, so the last frame of a paused or seeking
                    // video still arrives.
                    if (result == VideoWriteResult.Busy)
                        RetryVideoFrame(block, clockPosition);
                    else
                        FinishOrContinue(block, clockPosition);
                }
            }

            // If the operation never got queued (no dispatcher) or gets
            // aborted (dispatcher shutdown), the finally above never runs;
            // clear the in-progress flag here or the renderer would coalesce
            // away every subsequent frame for the rest of its lifetime.
            if (operation == null)
            {
                IsRenderingInProgress = false;
                return;
            }

            operation.Aborted += (s, e) => IsRenderingInProgress = false;
            if (operation.Status == DispatcherOperationStatus.Aborted)
                IsRenderingInProgress = false;
        }

        /// <summary>
        /// Swaps in the newest picture, if one arrived since the cycle began.
        /// </summary>
        /// <param name="block">The block holding the picture.</param>
        /// <param name="clockPosition">The clock position.</param>
        /// <returns>True when there was a newer picture.</returns>
        private bool TakeNextFrame(ref VideoBlock block, ref TimeSpan clockPosition)
        {
            lock (NextFrameLock)
            {
                if (NextBlock == null) return false;
                block = NextBlock;
                clockPosition = NextClockPosition;
                NextBlock = null;
                return true;
            }
        }

        /// <summary>
        /// Ends the rendering cycle, or stays in it for a picture that arrived during the write.
        /// </summary>
        /// <param name="block">The block holding the picture.</param>
        /// <param name="clockPosition">The clock position.</param>
        private void FinishOrContinue(VideoBlock block, TimeSpan clockPosition)
        {
            lock (NextFrameLock)
            {
                if (IsClosed || !TakeNextFrame(ref block, ref clockPosition))
                {
                    FinishRenderingCycle(block, clockPosition);
                    return;
                }
            }

            PostVideoFrame(block, clockPosition);
        }

        /// <summary>
        /// Tries the picture again, or a newer one, after a short wait that no thread sits through.
        /// </summary>
        /// <param name="block">The block holding the picture.</param>
        /// <param name="clockPosition">The clock position.</param>
        private async void RetryVideoFrame(VideoBlock block, TimeSpan clockPosition)
        {
            await Task.Delay(BusyBitmapRetryMilliseconds).ConfigureAwait(false);
            PostVideoFrame(block, clockPosition);
        }

        /// <summary>
        /// Initializes the target bitmap if not available and returns a pointer to the back-buffer for filling.
        /// </summary>
        /// <param name="block">The block.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool PrepareVideoFrameBuffer(VideoBlock block)
        {
            // Figure out what we need to do
            var needsCreation = (TargetBitmapData == null || TargetBitmap == null) && MediaElement.HasVideo;

            // Stride is intentionally NOT compared: VideoBlock over-allocates its row
            // stride to a 16-pixel boundary as a SIMD-overrun guard (see VideoBlock.Allocate),
            // so block.PictureBufferStride won't match WPF's tightly-packed BackBufferStride
            // whenever PixelWidth isn't already mod-16. WriteVideoFrameBuffer copies row-by-row
            // when the strides differ.
            var needsModification = MediaElement.HasVideo && TargetBitmap != null && TargetBitmapData != null &&
                (TargetBitmapData.PixelWidth != block.PixelWidth ||
                TargetBitmapData.PixelHeight != block.PixelHeight);

            var hasValidDimensions = block.PixelWidth > 0 && block.PixelHeight > 0;

            if ((!needsCreation && !needsModification) && hasValidDimensions)
                return TargetBitmapData != null;

            if (!hasValidDimensions)
            {
                TargetBitmap = null;
                return false;
            }

            // Instantiate or update the target bitmap
            TargetBitmap = new WriteableBitmap(
                block.PixelWidth, block.PixelHeight, DpiX, DpiY, MediaPixelFormats[Constants.VideoPixelFormat], null);

            return TargetBitmapData != null;
        }

        /// <summary>
        /// Loads that target data buffer with block data.
        /// </summary>
        /// <param name="block">The source.</param>
        /// <param name="clockPosition">Current clock position.</param>
        /// <returns>What became of the picture. A busy one must be tried again.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private unsafe VideoWriteResult TryWriteVideoFrameBuffer(VideoBlock block, TimeSpan clockPosition)
        {
            var bitmap = TargetBitmap;
            var target = TargetBitmapData;
            if (bitmap == null || target == null || block == null || block.IsDisposed || !block.TryAcquireReaderLock(out var readLock))
                return VideoWriteResult.Skipped;

            // The video block is now locked for reading
            var isBitmapLocked = false;
            try
            {
                // The bitmap was made before the lock. Since then the decoder may have refilled the
                // block with a picture of another size (VideoDisplayWidth changes while playing).
                // Copying that one wrote past the end of the bitmap and ended the process. Its
                // own turn to be shown comes with a bitmap of its size.
                if (block.PixelWidth != target.PixelWidth || block.PixelHeight != target.PixelHeight
                    || block.BufferLength < (long)block.PictureBufferStride * block.PixelHeight)
                    return VideoWriteResult.Skipped;

                // Never wait for the bitmap. Lock() blocks the UI thread until WPF's render thread has
                // copied the previous picture, so one slow frame there froze the whole application.
                isBitmapLocked = bitmap.TryLock(TimeSpan.Zero);
                if (!isBitmapLocked) return VideoWriteResult.Busy;

                // The block's row stride is over-allocated to a 16-pixel boundary to
                // absorb sws_scale SIMD tail writes (see VideoBlock.Allocate). When
                // the visible width isn't already mod-16, that source stride won't
                // match WPF's tightly-packed back buffer stride, so we copy
                // row-by-row instead of one contiguous block.
                var srcStride = block.PictureBufferStride;
                var dstStride = target.Stride;
                var src = (byte*)block.Buffer.ToPointer();
                var dst = (byte*)target.Scan0.ToPointer();

                if (srcStride == dstStride)
                {
                    var bufferLength = Math.Min(block.BufferLength, target.BufferLength);
                    Buffer.MemoryCopy(src, dst, bufferLength, bufferLength);
                }
                else
                {
                    var rowBytes = (uint)(block.PixelWidth * target.BytesPerPixel);
                    for (var y = 0; y < block.PixelHeight; y++)
                        Buffer.MemoryCopy(src + (y * srcStride), dst + (y * dstStride), rowBytes, rowBytes);
                }

                // with the locked video block, raise the rendering video event.
                MediaElement?.RaiseRenderingVideoEvent(block, target, clockPosition);

                // Mark the region as dirty so it's updated on the UI
                bitmap.AddDirtyRect(target.UpdateRect);
                return VideoWriteResult.Written;
            }
            finally
            {
                readLock.Dispose();
                if (isBitmapLocked) bitmap.Unlock();
            }
        }
    }
}
