using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Tools;

namespace ImageServer
{
    public struct FrameTime
    {
        public int Frame { get; set; }
        public DateTime Time { get; set; }
        public double Seconds { get; set; }
    }

    public static class FrameTimeExt
    {
        public static DateTime FirstFrame(this IEnumerable<FrameTime> frameTimes)
        {
            var possibleFirstFrames = frameTimes.Where(r => r.Frame == 1);
            if (possibleFirstFrames.Any())
            {
                return possibleFirstFrames.First().Time;
            }

            return default(DateTime);
        }

        public static TimeSpan GetMediaTime(this IEnumerable<FrameTime> frameTimes, DateTime dateTime, TimeSpan latency)
        {
            if (!frameTimes.Any())
            {
                return default(TimeSpan);
            }

            FrameTime closest = frameTimes.OrderBy(r => Math.Abs(r.Time.Ticks - dateTime.Ticks)).First();

            TimeSpan difference = dateTime - closest.Time;

            TimeSpan mediaTime = TimeSpan.FromSeconds(closest.Seconds) + difference;

            // A recording that carried on after its capture device dropped out and came back has two frame times next
            // to each other in the video and the length of the dropout apart in real time. Nothing was recorded for a
            // moment between them: it's the last frame before or the first after, whichever is nearer, not as far
            // into the video that follows as the moment is into the gap.
            FrameTime before = closest;
            FrameTime after = closest;
            bool hasBefore = false;
            bool hasAfter = false;
            foreach (FrameTime frameTime in frameTimes)
            {
                if (frameTime.Time <= dateTime)
                {
                    if (!hasBefore || frameTime.Time > before.Time)
                    {
                        before = frameTime;
                        hasBefore = true;
                    }
                }
                else if (!hasAfter || frameTime.Time < after.Time)
                {
                    after = frameTime;
                    hasAfter = true;
                }
            }

            if (hasBefore && hasAfter && before.Seconds <= after.Seconds
                && (mediaTime.TotalSeconds < before.Seconds || mediaTime.TotalSeconds > after.Seconds))
            {
                bool nearerBefore = dateTime - before.Time <= after.Time - dateTime;
                mediaTime = TimeSpan.FromSeconds(nearerBefore ? before.Seconds : after.Seconds);
            }

            return mediaTime + latency;
        }

        public static DateTime GetRealTime(this IEnumerable<FrameTime> frameTimes, TimeSpan media, TimeSpan latency)
        {
            if (!frameTimes.Any())
            {
                return default(DateTime);
            }

            FrameTime closest = frameTimes.OrderBy(r => Math.Abs(r.Seconds - media.TotalSeconds)).First();

            double difference = media.TotalSeconds - closest.Seconds;

            DateTime output = closest.Time + TimeSpan.FromSeconds(difference);

            output -= latency;
            return output;
        }
    }
}
