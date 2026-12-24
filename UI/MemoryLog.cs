using System;
using System.Diagnostics;
using System.Threading;
using Composition;
using Microsoft.Xna.Framework.Graphics;
using Tools;

namespace UI
{
    // Writes how much memory the app's using to the log every two minutes. If it grows during an event, the log shows
    // since when and which kind: the app's in all, .NET's part of that, or the graphics card's.
    public class MemoryLog : IDisposable
    {
        private const int firstMs = 10 * 1000;
        private const int intervalMs = 2 * 60 * 1000;

        private const long MB = 1024 * 1024;

        private readonly object writeLock = new object();
        private readonly Timer timer;

        // Null if the platform can't tell.
        private IGraphicsDeviceWatch graphics;
        private bool disposed;

        public MemoryLog(PlatformTools platformTools, GraphicsDevice graphicsDevice)
        {
            try
            {
                graphics = platformTools.WatchGraphicsDevice(graphicsDevice);
            }
            catch (Exception e)
            {
                Logger.AllLog.LogException(this, e);
            }

            timer = new Timer(_ => Write(), null, firstMs, intervalMs);
        }

        public void Dispose()
        {
            timer.Dispose();

            // Waits for one that's being written.
            lock (writeLock)
            {
                disposed = true;
                graphics?.Dispose();
                graphics = null;
            }
        }

        private void Write()
        {
            lock (writeLock)
            {
                if (disposed)
                    return;

                // On a timer's thread, where an exception would close the app.
                try
                {
                    using (Process process = Process.GetCurrentProcess())
                    {
                        GCMemoryInfo pc = GC.GetGCMemoryInfo();

                        Logger.AllLog.Log(this, "App " + process.PrivateMemorySize64 / MB + " MB, .NET " + GC.GetTotalMemory(false) / MB + " MB, " + GraphicsText() +
                            process.HandleCount + " handles, " + process.Threads.Count + " threads. PC " + pc.MemoryLoadBytes / MB + " of " + pc.TotalAvailableMemoryBytes / MB + " MB in use");
                    }
                }
                catch (Exception e)
                {
                    Logger.AllLog.LogException(this, e);
                }
            }
        }

        private string GraphicsText()
        {
            if (graphics == null)
                return "";

            try
            {
                graphics.GetMemory(out long used, out long allowed);
                return "graphics " + used / MB + " of " + allowed / MB + " MB, ";
            }
            catch
            {
                // e.g. a graphics card that can't tell, or a driver that has just stopped.
                return "";
            }
        }
    }
}
