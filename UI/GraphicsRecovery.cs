using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Composition;
using Tools;

namespace UI
{
    // What to go back to when the app has been started again after the graphics driver stopped, passed on the command
    // line. See GraphicsRecovery.
    public class ReopenInfo
    {
        public Guid Event { get; set; }

        // The race that was running, if one was.
        public Guid Race { get; set; }

        public bool Review { get; set; }

        // The copy of the app this one takes over from.
        public int OldProcess { get; set; }

        public DateTime Stopped { get; set; }

        // How many times in a row it's come to this soon after starting.
        public int Attempt { get; set; }

        private const string argument = "--reopen";

        public string[] ToArguments()
        {
            return new string[] { argument, Event.ToString(), Race.ToString(), Review.ToString(), OldProcess.ToString(), Stopped.Ticks.ToString(), Attempt.ToString() };
        }

        // Null if the app was started as usual.
        public static ReopenInfo Parse(string[] args)
        {
            if (args == null || args.Length != 7 || args[0] != argument)
                return null;

            if (!Guid.TryParse(args[1], out Guid eventId) || !Guid.TryParse(args[2], out Guid race) || !bool.TryParse(args[3], out bool review) ||
                !int.TryParse(args[4], out int oldProcess) || !long.TryParse(args[5], out long stopped) || !int.TryParse(args[6], out int attempt))
                return null;

            return new ReopenInfo() { Event = eventId, Race = race, Review = review, OldProcess = oldProcess, Stopped = new DateTime(stopped), Attempt = attempt };
        }

        // The old copy has the timing system, the cameras and the web server's port until it's gone.
        public void WaitForOldProcess()
        {
            try
            {
                using (Process process = Process.GetProcessById(OldProcess))
                {
                    process.WaitForExit(30000);
                }
            }
            catch (ArgumentException)
            {
                // It's gone already.
            }
        }
    }

    // When Windows resets the graphics driver, everything the app has on the graphics card is lost for good. The picture
    // froze, the log filled with errors, and the app had to be killed. A new copy of the app is started instead, and goes
    // back to the event and the race that was running.
    public class GraphicsRecovery : IDisposable
    {
        private readonly PlatformTools platformTools;
        private readonly Func<ReopenInfo> prepare;
        private readonly DateTime started;
        private readonly int attempt;

        private readonly object watchLock = new object();
        private IGraphicsDeviceWatch watch;

        private readonly Thread thread;
        private readonly ManualResetEvent stop;

        private const int maxAttempts = 3;

        // prepare finishes off what's going on, and says what to go back to.
        public GraphicsRecovery(PlatformTools platformTools, ReopenInfo reopened, Func<ReopenInfo> prepare)
        {
            this.platformTools = platformTools;
            this.prepare = prepare;
            attempt = reopened != null ? reopened.Attempt : 0;
            started = DateTime.Now;
            stop = new ManualResetEvent(false);

            // A thread of its own, as the window's may be stuck in the driver.
            thread = new Thread(Watch);
            thread.Name = "Graphics Recovery";
            thread.IsBackground = true;
            thread.Start();
        }

        public void Dispose()
        {
            stop.Set();
            if (Thread.CurrentThread != thread)
            {
                thread.Join(1000);
            }

            lock (watchLock)
            {
                watch?.Dispose();
                watch = null;
            }
        }

        public void SetWatch(IGraphicsDeviceWatch newWatch)
        {
            lock (watchLock)
            {
                watch?.Dispose();
                watch = newWatch;
            }
        }

        private void Watch()
        {
            while (!stop.WaitOne(1000))
            {
                string problem = null;
                try
                {
                    lock (watchLock)
                    {
                        problem = watch?.GetProblem();
                    }
                }
                catch (Exception e)
                {
                    Logger.UI.LogException(this, e);
                }

                if (problem != null)
                {
                    Recover(problem);
                    return;
                }
            }
        }

        private void Recover(string problem)
        {
            Logger.UI.Log(this, "The graphics driver has stopped", problem, Logger.LogType.Error);

            ReopenInfo reopen = null;
            try
            {
                reopen = prepare();
            }
            catch (Exception e)
            {
                Logger.UI.LogException(this, e);
            }

            if (reopen == null)
            {
                reopen = new ReopenInfo();
            }

            // If it keeps on happening, starting again isn't going to help.
            reopen.Attempt = DateTime.Now - started < TimeSpan.FromMinutes(10) ? attempt + 1 : 1;
            reopen.Stopped = DateTime.Now;
            reopen.OldProcess = Environment.ProcessId;

            bool restarted = false;
            if (reopen.Attempt <= maxAttempts)
            {
                Logger.UI.Log(this, "Starting the app again", string.Join(" ", reopen.ToArguments()));
                try
                {
                    restarted = platformTools.StartAgain(reopen.ToArguments());
                }
                catch (Exception e)
                {
                    Logger.UI.LogException(this, e);
                }
            }

            if (!restarted)
            {
                Logger.UI.Log(this, "The app wasn't started again", "Attempt " + reopen.Attempt, Logger.LogType.Error);
                platformTools.ShowSystemMessage("The graphics driver keeps stopping, so FPVTrackside has to close.\n\nRestart the computer, then open the event again. The races and the laps so far are saved.");
            }

            // Closing it the usual way goes through the driver, and can hang. Everything's been saved. The log is written
            // out a moment after it's logged.
            Thread.Sleep(1000);
            Process.GetCurrentProcess().Kill();
        }
    }
}
