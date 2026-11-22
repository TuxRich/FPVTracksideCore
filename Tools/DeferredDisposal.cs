using System;
using System.Collections.Generic;

namespace Tools
{
    // Textures let go by a thread that isn't the one drawing, e.g. a video source's, cleaned up by the video thread.
    // They can't be disposed there and then. The frame being drawn may have one queued in a sprite batch, or be
    // copying a video frame into it, and Direct3D then fails the frame or takes the app down with an access violation.
    // They wait here for the drawing thread, which disposes them between frames.
    public static class DeferredDisposal
    {
        private static readonly List<IDisposable> waiting = new List<IDisposable>();

        public static void Add(IDisposable disposable)
        {
            if (disposable == null)
                return;

            lock (waiting)
            {
                waiting.Add(disposable);
            }
        }

        // For the drawing thread, once a frame is drawn and nothing is part way through using a texture.
        public static void DisposeWaiting()
        {
            IDisposable[] disposables;
            lock (waiting)
            {
                if (waiting.Count == 0)
                    return;

                disposables = waiting.ToArray();
                waiting.Clear();
            }

            foreach (IDisposable disposable in disposables)
            {
                try
                {
                    disposable.Dispose();
                }
                catch (Exception e)
                {
                    Logger.UI.LogException(disposable, e);
                }
            }
        }
    }
}
