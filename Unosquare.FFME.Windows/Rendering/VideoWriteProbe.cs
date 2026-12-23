namespace Unosquare.FFME.Rendering
{
    using System;

    /// <summary>
    /// What became of one attempt to put a video picture on the screen.
    /// </summary>
    public enum VideoWriteResult
    {
        /// <summary>The picture is in the bitmap.</summary>
        Written,

        /// <summary>WPF was still copying the previous picture. The same picture is tried again.</summary>
        Busy,

        /// <summary>Nothing was written because the picture is held.</summary>
        Held,

        /// <summary>Nothing was written: the media closed, or the picture did not fit the bitmap.</summary>
        Skipped,
    }

    /// <summary>
    /// Lets a performance measurement follow the video writes. They run inside WPF's own frame
    /// callback, so timing dispatcher operations no longer finds them.
    /// </summary>
    public static class VideoWriteProbe
    {
        /// <summary>
        /// Gets or sets what receives each attempt and the time it took, on the thread that made it.
        /// </summary>
        public static Action<TimeSpan, VideoWriteResult> Observer { get; set; }
    }
}
