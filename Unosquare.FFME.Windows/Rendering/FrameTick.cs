namespace Unosquare.FFME.Rendering
{
    using System;
    using System.Collections.Generic;
    using System.Windows.Media;

    /// <summary>
    /// Runs work at the start of WPF's next frame, on the thread that queued it.
    /// </summary>
    internal static class FrameTick
    {
        /// <summary>
        /// How many frames without work before WPF is left alone again. Starting to listen costs a
        /// render pass of its own, so a playing video keeps listening between its pictures.
        /// </summary>
        private const int IdleFrames = 60;

        [ThreadStatic]
        private static List<Action> Pending;

        [ThreadStatic]
        private static bool IsListening;

        [ThreadStatic]
        private static int EmptyFrames;

        /// <summary>
        /// Queues work for the next frame.
        /// </summary>
        /// <param name="work">The work.</param>
        public static void Post(Action work)
        {
            Pending ??= new List<Action>();
            Pending.Add(work);
            if (IsListening) return;

            IsListening = true;
            CompositionTarget.Rendering += OnFrame;
        }

        private static void OnFrame(object sender, EventArgs e)
        {
            if (Pending.Count == 0)
            {
                if (++EmptyFrames < IdleFrames) return;
                EmptyFrames = 0;
                IsListening = false;
                CompositionTarget.Rendering -= OnFrame;
                return;
            }

            EmptyFrames = 0;
            var work = Pending;
            Pending = new List<Action>();
            foreach (var item in work) item();
        }
    }
}
